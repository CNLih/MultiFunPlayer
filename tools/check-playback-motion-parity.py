#!/usr/bin/env python3
"""Run pinned desktop D09 source bodies and a frozen Linux evaluator on identical virtual ticks."""
import argparse
from collections import defaultdict
import hashlib
import json
import math
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as xml

ROOT = Path(__file__).resolve().parents[1]
REF = 'daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1'
PROVIDERS = {name: f'MotionProvider/ViewModels/{name}MotionProvider.cs'
             for name in ('Random', 'Pattern', 'CustomCurve', 'LoopingScript')}
SCRIPT = 'UI/Controls/ViewModels/ScriptViewModel.cs'
COMMON = ('Common/Keyframe.cs', 'Common/KeyframeCollection.cs', 'Common/Utils/MathUtils.cs')
ASSEMBLIES = ('MultiFunPlayer.Core', 'MultiFunPlayer.Application')
TICKS = 420
SCENARIOS = 48


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def source_block(text, start, end):
    """Slice at anchored declaration lines, never infer braces from string literals."""
    lines = text.splitlines(keepends=True)
    a, = (i for i, line in enumerate(lines) if line.rstrip('\r\n') == start)
    b, = (i for i, line in enumerate(lines) if line.rstrip('\r\n') == end and i > a)
    return ''.join(lines[a:b])


def extract(src):
    blocks = {'PatternType': source_block(src[PROVIDERS['Pattern']], 'public enum PatternType', '[DisplayName("Pattern")]')}
    for name, kind in (('Random', 'Random'), ('Pattern', 'Pattern'), ('CustomCurve', 'Curve'), ('LoopingScript', 'Loop')):
        end = ('    public void SelectScript()' if name == 'LoopingScript' else
               f'    public static void RegisterActions(IShortcutManager s, Func<DeviceAxis, {name}MotionProvider> getInstance)')
        original = source_block(src[PROVIDERS[name]], '    public override void Update(double deltaTime)', end)
        blocks[kind] = original
    view = src[SCRIPT]
    blocks['UpdateMotionProvider'] = source_block(view, '                bool UpdateMotionProvider()', '                bool UpdateTransition()')
    blocks['ApplyValues'] = source_block(view, '                void ApplyValues()', '                void UpdateSync()')
    blocks['UpdateSync'] = source_block(view, '                void UpdateSync()', '                bool CheckIfAutoHomeAllowed()')
    blocks['AutoHome'] = source_block(view, '                bool CheckIfAutoHomeAllowed()', '                void UpdateSmartLimit()')
    blocks['GetSyncProgress'] = source_block(
        view, '    private double GetSyncProgress(double time, double duration) => '
        'MathUtils.Clamp01(Math.Pow(2, -10 * MathUtils.Clamp01(time / duration)));',
        '    private void ResetSync(bool isSyncing = true, params DeviceAxis[] axes) => '
        'ResetSync(isSyncing, axes?.AsEnumerable());')

    declarations = ['using MultiFunPlayer.Common;', blocks['PatternType']]
    for key in ('Random', 'Pattern', 'Curve', 'Loop'):
        declarations.append(f'internal sealed partial class {key}Kernel\n{{\n{blocks[key]}\n}}')
    declarations.append('''internal sealed partial class LegacyEvaluation
{
    private void Evaluate(AxisId axis, MotionSettings settings, MotionContext context, double deltaTime)
    {
        var providerSyncs = MotionProviderManager.SyncRequests;
        UpdateMotionProvider();
        // The fixture delivers desktop RequestSync immediately on the same tick.
        if (MotionProviderManager.SyncRequests != providerSyncs)
            state.SyncTime = SyncSettings.Duration;
        var autoHomeAllowed = CheckIfAutoHomeAllowed();
        if (!autoHomeAllowed) ResetAutoHome();
        ApplyValues();
        if (autoHomeAllowed) UpdateAutoHome();
        if (context.LastIsAutoHoming && !context.IsAutoHoming) state.SyncTime = SyncSettings.Duration;
        UpdateSync();
''' + ''.join(blocks[k] for k in ('UpdateMotionProvider', 'ApplyValues', 'UpdateSync', 'AutoHome'))
        + '\n    }\n' + blocks['GetSyncProgress'] + '\n}')
    return '\n'.join(declarations), {key: hashlib.sha256(value.encode()).hexdigest() for key, value in blocks.items()}


def audit(trace, require_extended=True):
    groups = defaultdict(lambda: {'ticks': 0, 'valueMismatchTicks': 0, 'rawMismatchTicks': 0,
        'insideMismatchTicks': 0, 'syncMismatchTicks': 0, 'linkedHomeMismatchTicks': 0,
        'referenceSyncTicks': 0, 'referenceLinkedHomeTicks': 0, 'maxValueAbsError': 0.0,
        'referenceUpdates': 0, 'referenceSyncRequests': 0})
    mismatch_groups = set()
    examples = []

    def difference(a, b):
        if a is None and b is None:
            return 0.0
        if all(type(x) in (int, float) and math.isfinite(x) for x in (a, b)):
            return abs(a - b)
        return None

    with trace.open(encoding='utf-8') as stream:
        for number, line in enumerate(stream, 1):
            row = json.loads(line)
            name = '/'.join(row[k] for k in ('fixture', 'motion', 'axis'))
            stats = groups[name]
            if stats['ticks'] != row['tick'] or stats['ticks'] >= TICKS:
                raise ValueError(f'missing, duplicated or out-of-order tick in {name} at row {number}')
            if not (0 < row['delta'] <= .25 and type(row['playing']) is bool and
                    row['referenceProviderUpdates'] - stats['referenceUpdates'] in (0, 1) and
                    row['referenceSyncRequests'] >= stats['referenceSyncRequests']):
                raise ValueError(f'invalid virtual timing or reference counters at row {number}')
            stats['ticks'] += 1
            stats['referenceUpdates'] = row['referenceProviderUpdates']
            stats['referenceSyncRequests'] = row['referenceSyncRequests']
            value, raw = (difference(row[ref], row[cand]) for ref, cand in (
                ('reference', 'candidate'), ('referenceRaw', 'candidateRaw')))
            if value is not None:
                stats['maxValueAbsError'] = max(stats['maxValueAbsError'], value)
            stats['referenceSyncTicks'] += row['referenceSync']
            stats['referenceLinkedHomeTicks'] += row['referenceLinkedHome']
            flags = (value is None or value > 1e-6, raw is None or raw > 1e-6,
                     row['referenceInside'] != row['candidateInside'], row['referenceSync'] != row['candidateSync'],
                     row['referenceLinkedHome'] != row['candidateLinkedHome'])
            for field, flag in zip(('valueMismatchTicks', 'rawMismatchTicks', 'insideMismatchTicks', 'syncMismatchTicks',
                                    'linkedHomeMismatchTicks'), flags, strict=True):
                stats[field] += flag
            if any(flags) and name not in mismatch_groups:
                examples.append(row)
                mismatch_groups.add(name)
    if len(groups) != SCENARIOS or any(x['ticks'] != TICKS or not x['referenceUpdates'] for x in groups.values()):
        raise ValueError(f'incomplete motion fixture: {len(groups)} scenarios, expected {SCENARIOS}')
    if require_extended:
        # Explicit positive and negative controls: a sync path that never ran
        # on either side must not masquerade as equality of active sync ramps.
        for duration in ('0.22', '4'):
            for threshold in ('0.8', '1', '1.2'):
                state = groups[f'gap-sync-{duration}-{threshold}/Pattern-Triangle/R0']
                should_sync = threshold != '1.2'
                if ((state['referenceSyncTicks'] > 0) != should_sync
                        or state['referenceSyncRequests'] != (2 if should_sync else 0)):
                    raise ValueError(f'invalid gap coverage ({duration}, {threshold})')
            for enabled in ('True', 'False'):
                state = groups[f'curve-end-sync-{duration}-{enabled}/Curve-Linear-End/R0']
                if ((state['referenceSyncTicks'] > 0) != (enabled == 'True')
                        or state['referenceSyncRequests'] != int(enabled == 'True')):
                    raise ValueError(f'invalid curve completion coverage ({duration}, {enabled})')
        for limited in ('True', 'False'):
            state = groups[f'linked-home-{limited}/Random-linked-home/R0']
            if not 0 < state['referenceLinkedHomeTicks'] < TICKS:
                raise ValueError(f'missing linked-axis home start or stop ({limited})')
    return {'result': 'fail' if examples else 'pass', 'ticks': SCENARIOS * TICKS, 'scenarios': dict(groups),
            'firstMismatchPerScenario': examples, 'traceSha256': sha(trace)}


def run(args, report):
    frozen = {name: args.frozen.resolve(strict=True) / f'{name}.dll' for name in ASSEMBLIES}
    report['candidateAssemblySha256'] = {p.name: sha(p) for p in frozen.values()}
    fixture = sorted((ROOT / 'tools/PlaybackMotionParity').glob('*.cs')) + [ROOT / 'tools/PlaybackMathParity/LegacyInterop.cs']
    report['harnessSha256'] = {p.name: sha(p) for p in [*fixture, Path(__file__)]}
    raw = {p: subprocess.check_output(['git', 'show', f'{REF}:Source/MultiFunPlayer/{p}'], cwd=ROOT, timeout=15)
           for p in (*COMMON, *PROVIDERS.values(), SCRIPT)}
    report['legacySourceSha256'] = {p: hashlib.sha256(v).hexdigest() for p, v in raw.items()}
    generated, report['legacyExtractedBlocksSha256'] = extract({p: b.decode('utf-8-sig') for p, b in raw.items()})
    trace = args.output.with_suffix('.vectors.jsonl')
    with tempfile.TemporaryDirectory(prefix='mfp-motion-oracle-') as directory:
        work = Path(directory)
        (work / 'LegacyExtracted.cs').write_text(generated, encoding='utf-8')
        for name in COMMON:
            (work / Path(name).name).write_bytes(raw[name])
        for p in fixture:
            (work / p.name).write_bytes(p.read_bytes())
        project = xml.Element('Project', Sdk='Microsoft.NET.Sdk')
        properties = xml.SubElement(project, 'PropertyGroup')
        for tag, value in [('TargetFramework', 'net10.0'), ('OutputType', 'Exe'), ('ImplicitUsings', 'enable'),
                           ('Nullable', 'enable'), ('NuGetAudit', 'false')]:
            xml.SubElement(properties, tag).text = value
        items = xml.SubElement(project, 'ItemGroup')
        for name, dll in frozen.items():
            item = xml.SubElement(items, 'Reference', Include=name)
            xml.SubElement(item, 'HintPath').text = str(dll)
            if name.endswith('.Core'):
                xml.SubElement(item, 'Aliases').text = 'frozenCore'
        csproj, build = work / 'Probe.csproj', work / 'out'
        xml.ElementTree(project).write(csproj, encoding='utf-8')
        with args.output.with_suffix('.build.log').open('wb') as log:
            subprocess.run([args.dotnet, 'build', csproj, '-c', 'Release', '-o', build, '--nologo'],
                           cwd=ROOT, timeout=90, check=True, stdout=log, stderr=subprocess.STDOUT)
        if any(sha(build / f.name) != report['candidateAssemblySha256'][f.name] for f in frozen.values()):
            raise ValueError('probe built against different candidate assemblies')
        with trace.open('wb') as vectors, args.output.with_suffix('.run.log').open('wb') as log:
            subprocess.run([args.dotnet, build / 'Probe.dll'], cwd=ROOT, timeout=60,
                           check=True, stdout=vectors, stderr=log)
    report.update(audit(trace))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--frozen', required=True, type=Path)
    p.add_argument('--output', required=True, type=Path)
    p.add_argument('--dotnet', default='dotnet')
    args = p.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {'result': 'error', 'legacyRevision': REF, 'tolerance': 1e-6,
              'scope': 'original D09 source bodies with fixture clocks and seed; virtual Linux evaluator, not WPF runtime',
              'notCovered': ['reference startup seed randomness', 'external transition', 'WPF shortcut/resource lifecycle',
                             'desktop event-aggregator delivery timing for curve-end sync', 'hardware']}
    try:
        run(args, report)
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        report['error'] = str(error)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + '\n', encoding='utf-8')
    print(f"{report['result']}: {args.output}")
    return {'pass': 0, 'fail': 1, 'error': 2}[report['result']]


if __name__ == '__main__':
    raise SystemExit(main())
