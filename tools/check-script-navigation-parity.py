#!/usr/bin/env python3
"""Pin desktop D13 navigation decisions and probe the corresponding frozen Linux surface."""
import argparse
from bisect import bisect_left
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import xml.etree.ElementTree as xml

ROOT = Path(__file__).resolve().parents[1]
REV = 'daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1'
VIEW = 'UI/Controls/ViewModels/ScriptViewModel.cs'
FILES = ['Common/Keyframe.cs', 'Common/KeyframeCollection.cs', 'Common/Utils/MathUtils.cs',
         *(f'Script/{name}.cs' for name in ('IScriptReader', 'IScriptResource', 'Chapter', 'ChapterCollection',
                                             'Bookmark', 'BookmarkCollection'))]
FIXTURE = ROOT / 'tools/ScriptNavigationParity'
SPEC = importlib.util.spec_from_file_location('soak', ROOT / 'tools/run-portable-soak.py')
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
sha = soak.sha256_file


def block(text, start, end):
    begin = text.index('\n' + start) + 1
    finish = text.index('\n' + end, begin) + 1
    return text[begin:finish]


def extract(view):
    methods = {
        'seek': block(view, '    private void SeekMediaToTime(double time)', '    private Task _autoSkipToScriptStartTask'),
        'scriptStart': block(view, '    private void SeekMediaToScriptStart(double offset, bool onlyWhenBefore)', '    public void ClearMediaLoop()'),
        'loopConfiguration': block(view, '    public void ClearMediaLoop()', '    #endregion'),
        'navigationDispatch': block(view, '        #region Media::Bookmark', '        #region Script::SkipGap'),
        'loopStep': block(view, '        void UpdateMediaLoop()', '        }') + '        }\n',
        'loopExplicitSeek': block(view, '            if (newPosition <= MediaLoopSegment.StartPosition - 1',
                                  '            UpdateCurrentPosition(newPosition);'),
        'loopInterval': block(view, '        const double mediaLoopUpdateInterval =', '').strip() + '\n',
        'loopSegment': block(view, 'internal sealed class MediaLoopSegment', 'public sealed class SeekRequestEventArgs')}
    host = 'using MultiFunPlayer.Common;\nusing MultiFunPlayer.Script;\ninternal sealed partial class LegacyNavigation\n{\n'
    host += ''.join(methods[k] for k in ('seek', 'scriptStart', 'loopConfiguration', 'loopStep', 'loopInterval'))
    host += '    internal void ObserveExplicitSeek(double newPosition)\n    {\n' + methods['loopExplicitSeek'] + '    }\n'
    host += '    private void LoadActions(ShortcutCapture s)\n    {\n' + methods['navigationDispatch'] + '\n    }\n}\n' + methods['loopSegment']
    return host, {key: hashlib.sha256(value.encode()).hexdigest() for key, value in methods.items()}



def expected_seek(records, action, position, selector):
    # Reference tables are normalized by the separately compared readers.
    # Evaluate shortcut destinations independently of the extracted wrappers.
    times = [at for _, at in records]
    if action == 'SeekToByName':
        return next(([at] for name, at in records if name.casefold() == selector.casefold()), [])
    if action == 'SeekToByIndex':
        index = selector
    elif action == 'SeekToNext':
        index = bisect_left(times, position + 1.5)
    elif action == 'SeekToPrev':
        index = bisect_left(times, position - 1.5) - 1
    else:
        raise ValueError(f'unknown oracle action: {action}')
    return [times[index]] if 0 <= index < len(times) else []

def audit_reference(path):
    groups = {}
    for line in path.read_text().splitlines():
        row = json.loads(line)
        groups.setdefault(row['kind'], []).append(row)
    expected_counts = {'metadata': 1, 'navigation': 44, 'script-start': 16, 'chapter-loop': 7, 'loop-config': 3, 'loop-cycle': 200,
                       'loop-edit': 9, 'loop-seek': 7}
    if {k: len(v) for k, v in groups.items()} != expected_counts:
        raise ValueError('reference does not cover the required fixtures')
    metadata, = groups['metadata']
    if metadata['legacy'] != metadata['linux'] or [a['axis'] for a in metadata['linux']] != ['L0', 'R0']:
        raise ValueError('Linux parsed metadata does not match the pinned desktop source')
    axis = metadata['legacy'][0]
    expected_chapters = [('Intro', .8, 1.9), ('连接段', 1.9, 2.7), ('Ending', 4.2, 6.)]
    if [(x['name'], x['start'], x['end']) for x in axis['chapters']] != expected_chapters:
        raise ValueError('fixture ceased covering negative, reversed and intersecting chapters')
    if [(x['name'], x['position']) for x in axis['bookmarks']] != [('Opening', .85), ('书签', 2.75), ('Later', 4.25)]:
        raise ValueError('fixture ceased covering negative and unordered bookmark metadata')
    decisions = {(x['type'], x['action'], x['position'], x['selector']): x['seeks'] for x in groups['navigation']}
    fields = {'Bookmark': [(x['name'], x['position']) for x in axis['bookmarks']],
              'Chapter': [(x['name'], x['start']) for x in axis['chapters']]}
    if len(decisions) != len(groups['navigation']) or any(seeks != expected_seek(fields[kind], action, pos, selector)
            for (kind, action, pos, selector), seeks in decisions.items()):
        raise ValueError('wrong or duplicate desktop navigation decision')
    starts = {(x['offset'], x['position'], x['gated']): x['seeks'] for x in groups['script-start']}
    expected_starts = {}
    for offset in (-5, 0, .25, 7):
        for position in (0, 2):
            for gated in (True, False):
                target_before_clamp = max(1 + offset, 0)  # First L0 movement after its opening flat segment.
                expected_starts[offset, position, gated] = [] if gated and target_before_clamp <= position else [min(6.5, target_before_clamp)]
    if starts != expected_starts:
        raise ValueError('script gap, only-when-before or target clamping mismatch')
    chapter_results = {x['position']: (x['start'], x['end'], x['seeks']) for x in groups['chapter-loop']}
    for position in (0, .8, 1.9, 2.05, 3.8, 6.4, 7.1):
        desired = next(((a, b) for _, a, b in expected_chapters if a <= position <= b), None)
        if desired is None:
            desired = next(((a, b) for _, a, b in expected_chapters if a - 1 <= position <= b + 1), None)
        expect = (None, None, []) if desired is None else (*desired, [desired[0]])
        if chapter_results.get(position) != expect:
            raise ValueError('chapter-loop intersection/epsilon or immediate seek mismatch')
    actual_ranges = {(x['start'], x['end']): (x['valid'], x['effectiveStart'], x['effectiveEnd'], x['seeks'])
                     for x in groups['loop-config']}
    if actual_ranges != {(1.1, 1.8): (True, 1.1, 1.8, [1.1]), (3.7, 3.9): (True, 3.7, 3.9, [3.7]),
                         (2., 1.): (False, None, 1., [])}:
        raise ValueError('segment activation or inverted range witness mismatch')
    expected_edits = [('start', 2, 2, None, []), ('end', 4, 2, 4, [2]),
                      ('start', 4, 4, None, []), ('end', 2, None, 2, []),
                      ('start', -.25, -.25, 2, [0]), ('end', None, -.25, None, []),
                      ('end', 3, -.25, 3, [0]), ('start', None, None, 3, []),
                      ('start', 2.5, 2.5, 3, [2.5])]
    if [(x['field'], x['value'], x['start'], x['end'], x['seeks']) for x in groups['loop-edit']] != expected_edits:
        raise ValueError('desktop segment endpoint editing or target clipping mismatch')
    expected_seeks = [(.999, False), (1., False), (1.001, True), (2., True),
                      (3.999, True), (4., False), (4.001, False)]
    if [(x['position'], x['active']) for x in groups['loop-seek']] != expected_seeks:
        raise ValueError('desktop discontinuous seek tolerance mismatch')
    loops = {}
    for start, end in ((1.1, 1.8), (3.7, 3.9)):
        entries = [x for x in groups['loop-cycle'] if (x['start'], x['end']) == (start, end)]
        if ([x['cycle'] for x in entries] != list(range(1, 101)) or
                any(x['seek'] != start or not end <= x['trigger'] < end + .111 for x in entries)):
            raise ValueError('desktop source did not produce repeated bounded segment seeks')
        loops[f'{start}-{end}'] = {'sourceSeeks': len(entries), 'maxObservedCheckOvershootSeconds': max(x['trigger']-end for x in entries),
                                  'periodRangeSeconds': [min(x['measuredElapsed'] for x in entries), max(x['measuredElapsed'] for x in entries)]}
    return {'rowCounts': expected_counts, 'axes': [x['axis'] for x in metadata['linux']],
            'sourceLoops': loops, 'traceSha256': sha(path)}


def audit_segment_candidate(reference_path, candidate_path):
    kinds = {'chapter-loop', 'loop-config', 'loop-cycle', 'loop-edit', 'loop-seek'}
    reference = [row for line in reference_path.read_text().splitlines() if (row := json.loads(line))['kind'] in kinds]
    candidate = [json.loads(line) for line in candidate_path.read_text().splitlines()]
    if len(candidate) != len(reference):
        raise ValueError(f'expected {len(reference)} portable segment rows, received {len(candidate)}')
    for index, (want, actual) in enumerate(zip(reference, candidate, strict=True)):
        if want != actual:
            raise ValueError(f'portable segment mismatch at row {index}: expected {want!r}; actual {actual!r}')
    return {'status': 'pass', 'rows': len(candidate), 'exactCycleMatches': sum(x['kind'] == 'loop-cycle' for x in candidate),
            'traceSha256': sha(candidate_path), 'clock': '10 ms steps, immediate synthetic seek acknowledgement',
            'excluded': ['server route integration', 'TCP output', 'real media clocks and Windows runtime']}


def live(args, fixture, assembly, report):
    base = f'http://127.0.0.1:{soak.free_port()}'
    token = secrets.token_urlsafe(24)
    with tempfile.TemporaryDirectory(prefix='mfp-navigation-api-') as directory:
        temp = Path(directory)
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{n.upper()}_ROOT': str(temp / n) for n in ('config', 'keys', 'logs', 'scripts')})
        with args.output.with_suffix('.server.log').open('wb') as sink:
            proc = subprocess.Popen([args.dotnet, str(assembly)], cwd=assembly.parent, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method='GET', body=None):
            return soak.request_json(base, path, token, method, body)

        try:
            soak.wait_for_live(base, 15)
            id = 'navigation.funscript'
            raw = fixture.read_text(encoding='utf-8')
            api('/api/v1/scripts', 'POST', {'id': id, 'content': raw})
            catalog = api(f'/api/v1/scripts/{id}')
            if catalog['content'] != raw:
                raise ValueError('metadata bytes did not round-trip through the live script catalog')
            api('/api/v1/scripts/load', 'POST', {'id': id})
            status = api('/api/v1/player/seek', 'POST', {'positionSeconds': 2.75})
            if status['positionSeconds'] != 2.75:
                raise ValueError('published player did not accept manual seek to bookmark time')
            commands = api('/api/v1/capabilities')['commands']
            published = api('/openapi/v1.json')['paths']
            markers = ('bookmark', 'chapter', 'script-start', 'scriptstart', 'segment-loop', 'segmentloop')
            matching = [name for name in sorted(set(commands) | set(published)) if any(m in name.lower() for m in markers)]
            report.update(catalogExactContentMatch=True, manualSeekPosition=status['positionSeconds'],
                          publishedCommands=commands, matchingNavigationOrSegmentOperationNames=matching,
                          parityThroughPublicNavigation='not demonstrated' if matching else 'not exposed by published surface')
        finally:
            if not soak.stop_process(proc):
                raise ValueError('isolated candidate process did not shut down gracefully')


def run(args, report):
    frozen = args.frozen.resolve(strict=True)
    fixture, trace = FIXTURE / 'scenario.funscript', args.output.with_suffix('.vectors.jsonl')
    server = frozen / 'MultiFunPlayer.Server.dll'
    candidate_trace = args.output.with_suffix('.segment-candidate.jsonl')
    report['assemblySha256'] = {p.name: sha(p) for p in frozen.glob('MultiFunPlayer.*.dll')}
    report['fixtureAndHarnessSha256'] = {p.name: sha(p) for p in (fixture, Path(__file__), *FIXTURE.glob('*.cs'))}
    reference = {name: subprocess.check_output(['git', 'show', f'{REV}:Source/MultiFunPlayer/{name}'],
                                              cwd=ROOT, timeout=10) for name in [*FILES, VIEW]}
    report['legacySourceSha256'] = {k: hashlib.sha256(v).hexdigest() for k, v in reference.items()}
    generated, report['legacyExtractedBlocksSha256'] = extract(reference[VIEW].decode('utf-8-sig'))
    with tempfile.TemporaryDirectory(prefix='mfp-navigation-oracle-') as directory:
        temp = Path(directory)
        (temp / 'Commands.cs').write_text(generated, encoding='utf-8')
        for name in FILES:
            (temp / Path(name).name).write_bytes(reference[name])
        for src in [*FIXTURE.glob('*.cs'), ROOT / 'tools/PlaybackMathParity/LegacyInterop.cs']:
            (temp / src.name).write_bytes(src.read_bytes())
        project = xml.Element('Project', Sdk='Microsoft.NET.Sdk')
        props = xml.SubElement(project, 'PropertyGroup')
        for key, value in [('OutputType','Exe'),('TargetFramework','net10.0'),('ImplicitUsings','enable'),('Nullable','enable'),('NuGetAudit','false')]:
            xml.SubElement(props, key).text = value
        refs = {'MultiFunPlayer.Core': 'frozenCore', 'Newtonsoft.Json': None}
        if args.segment_candidate:
            xml.SubElement(props, 'DefineConstants').text = 'SEGMENT_CANDIDATE'
            refs['MultiFunPlayer.Application'] = 'portableApplication'
        references = xml.SubElement(project, 'ItemGroup')
        for name, alias in refs.items():
            node = xml.SubElement(references, 'Reference', Include=name)
            xml.SubElement(node, 'HintPath').text = str(frozen / f'{name}.dll')
            if alias is not None:
                xml.SubElement(node, 'Aliases').text = alias
        file, build = temp / 'Reference.csproj', temp / 'out'
        xml.ElementTree(project).write(file, encoding='utf-8')
        with args.output.with_suffix('.build.log').open('wb') as log:
            subprocess.run([args.dotnet, 'build', file, '-c', 'Release', '-o', build, '--nologo'], cwd=ROOT,
                           timeout=90, stdout=log, stderr=subprocess.STDOUT, check=True)
        if any(sha(build / (name + '.dll')) != sha(frozen / (name + '.dll')) for name in refs):
            raise ValueError('copied candidate libraries differ from the named freeze')
        with trace.open('wb') as out, args.output.with_suffix('.run.log').open('wb') as log:
            subprocess.run([args.dotnet, build / 'Reference.dll', fixture, *([candidate_trace] if args.segment_candidate else [])], stdout=out, stderr=log, timeout=30, check=True)
    report['referenceAndCore'] = audit_reference(trace)
    if args.segment_candidate:
        report['segmentCandidate'] = audit_segment_candidate(trace, candidate_trace)
    live(args, fixture, server, report.setdefault('publishedLinux', {}))
    report['status'] = 'pass for source and portable segment decisions only' if args.segment_candidate \
        else 'pass for reference and metadata only'


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--dotnet', default='dotnet')
    p.add_argument('--frozen', required=True, type=Path)
    p.add_argument('--output', required=True, type=Path)
    p.add_argument('--segment-candidate', action='store_true', help='also compare shared Application segment decisions')
    args = p.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {'status': 'fail', 'legacyRevision': REV,
              'scope': 'pinned desktop methods under synthetic clock, portable Core metadata and isolated Linux HTTP',
              'd13FullNavigationAndSegments': 'not passed; real command execution not established'}
    try:
        run(args, report)
    except (ValueError, KeyError, OSError, RuntimeError, subprocess.SubprocessError) as error:
        report['error'] = str(error)
    args.output.write_text(json.dumps(report, indent=2, ensure_ascii=False) + '\n', encoding='utf-8')
    print(f"{report['status']}: {args.output}")
    return int(report['status'] == 'fail')


if __name__ == '__main__':
    raise SystemExit(main())
