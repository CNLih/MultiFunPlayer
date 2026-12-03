#!/usr/bin/env python3
"""Independently verify raw source-oracle traces and one virtual Funscript.

This does not execute WPF, an fnOS appliance, or physical actuators. Paths and
hashes identify the inputs; this is not authentication of a third-party report.
"""
import argparse
from bisect import bisect_left, bisect_right
from collections import Counter
import csv
import hashlib
from itertools import zip_longest
import json
import math
from pathlib import Path

LEGACY = 'daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1'
DLLS = tuple(f'MultiFunPlayer.{name}.dll' for name in ('Core', 'Application', 'Infrastructure', 'Server'))
EXPECTED = {'math': 123396, 'sync': 123060, 'home': 158560, 'limits': 576, 'encoder': 528, 'polled': 84, 'motion': 20160}


def need(condition, reason):
    if not condition:
        raise ValueError(reason)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def maximum_error(a, b):
    if a is None and b is None:
        return 0.0
    if all(type(n) in (int, float) and math.isfinite(n) for n in (a, b)):
        return abs(a - b)
    return math.inf


def lines(path):
    with path.open(encoding='utf-8') as stream:
        for line in stream:
            yield json.loads(line)


def inspect_rows(label, rows, motion_scenarios=None):
    count = Counter()
    max_error = 0.0
    for i, row in enumerate(rows):
        count['rows'] += 1
        numeric = []
        flags = []
        if label == 'math':
            count[row['mode'], row['stage']] += 1
            numeric = [('reference', 'candidate')]
            if row['stage'] == 'routed':
                count[row['mode'], 'missing'] += row['reference'] is None
                numeric.append(('referenceFinal', 'candidateFinal'))
        elif label in ('sync', 'home'):
            numeric = [('reference', 'candidate'), ('referenceRaw', 'candidateRaw')]
            flags = [('referenceSync', 'candidateSync')]
            if label == 'home':
                flags.append(('referenceHome', 'candidateHome'))
        elif label == 'limits':
            numeric = [('reference', 'candidate')]
            flags = [('referenceSmart', 'candidateSmart'), ('referenceSpeed', 'candidateSpeed')]
            need(row['capExceeded'] is False, f'{label} row {i}: speed cap exceeded')
        elif label == 'motion':
            identity = '/'.join(row[key] for key in ('fixture', 'motion', 'axis'))
            need(type(row['tick']) is int and row['tick'] == count[identity], f'motion row {i}: missing or repeated tick')
            count[identity] += 1
            numeric = [('reference', 'candidate'), ('referenceRaw', 'candidateRaw')]
            flags = [('referenceInside', 'candidateInside'), ('referenceSync', 'candidateSync'),
                     ('referenceLinkedHome', 'candidateLinkedHome')]
            need(all(type(row[key]) is bool for pair in flags for key in pair), f'motion row {i}: nonboolean state')
        elif label == 'encoder':
            count[row['precision']] += 1
            flags = [('legacy', 'linux')]
        else:
            numeric = [('ExpectedTarget', 'target'), ('ExpectedDuration', 'duration')]
            if row['comparable'] is True:
                count['comparable'] += 1
                count['nonempty'] += bool(row['windowsSource'])
                flags = [('windowsSource', 'portableBytesWhenGivenEvent')]
            else:
                need(row['comparable'] is False and row['scenario'] == 'first-boundary-no-from'
                     and row['duration'] is None and row['portableBytesWhenGivenEvent'] is None,
                     f'{label} row {i}: unexpected incomparable case')
                count['missingDuration'] += 1
        need(all(row[k] == row[m] for k, m in flags), f'{label} row {i}: state or bytes mismatch')
        error = max((maximum_error(row[k], row[m]) for k, m in numeric), default=0.0)
        need(error <= 1e-6, f'{label} row {i}: numeric mismatch')
        max_error = max(max_error, error)
    need(count['rows'] == EXPECTED[label], f'{label}: incomplete raw row coverage')
    if label == 'motion':
        scenarios = set(count) - {'rows'}
        need(len(scenarios) == 48 and set(motion_scenarios) == scenarios and all(count[scene] == 420 for scene in scenarios),
             'motion scenario coverage differs')
        need(all(f'linked-{selected}/Random-desktop/R{axis}' in scenarios
                 for selected in ('False', 'True') for axis in range(3))
             and all(f'linked-home-{selected}/Random-linked-home/R0' in scenarios for selected in ('False', 'True')),
             'motion linked coverage absent')
        return {'rows': count['rows'], 'scenarios': len(scenarios), 'maxAbsError': max_error}
    if label == 'math':
        need(all((count[mode, 'kernel'], count[mode, 'routed'], count[mode, 'missing']) == (975, 29874, 12000)
                 for mode in ('Linear', 'Pchip', 'Makima', 'Step')), 'missing interpolation coverage')
    if label == 'encoder':
        need((count[3], count[4]) == (264, 264), 'missing position precision coverage')
    if label == 'polled':
        need(tuple(count[key] for key in ('comparable', 'nonempty', 'missingDuration')) == (78, 32, 6),
             'missing polled byte or missing-duration coverage')
    return {'rows': count['rows'], 'maxAbsError': max_error,
            **({key: count[key] for key in ('comparable', 'nonempty', 'missingDuration')} if label == 'polled' else {})}


def inspect_producer(path):
    count = 0
    for row in lines(path):
        count += 1
        kind = row['referenceKind']
        expected = [] if kind is None else [{'Axis': 'L0', 'kind': kind, 'TargetValue': row['referenceTarget'],
                                              'DurationSeconds': row['referenceDuration']}]
        got = row['events']
        need(len(got) == len(expected) and all(x['Axis'] == y['Axis'] and x['kind'] == y['kind'] and
             all(maximum_error(x[k], y[k]) <= 1e-6 for k in ('TargetValue', 'DurationSeconds'))
             for x, y in zip(got, expected)), f'polled producer row {count}: event mismatch')
        if row['tick'] == 'same-segment-seek':
            need(row['StartsNewTimeline'] is True and not got, 'same-segment seek must not fabricate an event')
    need(count == 17, 'missing polled producer coverage')
    return count


def inspect_virtual(root, script, assemblies):
    report = json.loads((root / 'verification.json').read_text())
    for field, name in (('coreAssemblySha256', 'Core'), ('applicationAssemblySha256', 'Application')):
        need(report[field] == assemblies[f'MultiFunPlayer.{name}.dll'], 'virtual replay used a different build')
    frames = root / 'candidate/frames.csv'
    for field, path in (('script', script), ('frames', frames), ('timeline', root / 'timeline.jsonl'),
                        ('request', root / 'request.json')):
        need(report[field + 'Sha256'] == sha(path), f'virtual replay {field} hash mismatch')
    doc = json.loads(script.read_text(encoding='utf-8-sig'))
    need(not doc.get('axes') and not doc.get('inverted') and doc.get('range', 100) == 100,
         'virtual fixture must be one untransformed axis')
    ticks, positions = zip(*((x['at'], x['pos']) for x in doc['actions']))
    need(len(ticks) >= 2 and all(type(t) is int and t >= 0 for t in ticks)
         and all(x < y for x, y in zip(ticks, ticks[1:]))
         and all(type(p) is int and 0 <= p <= 100 for p in positions), 'invalid virtual fixture keys')
    times = sorted(set(range(0, ticks[-1] + 1001, 10)) | {t + d for t in ticks for d in (-1, 0, 1) if t + d >= 0})
    count, peak, hold, active = 0, 0.0, None, 0
    with frames.open(encoding='utf-8', newline='') as stream:
        for i, (at, row) in enumerate(zip_longest(times, csv.DictReader(stream))):
            need(at is not None and row is not None and int(row['sample_index']) == i
                 and int(row['monotonic_us']) == at * 1000 and float(row['media_position_ms']) == at
                 and row['state'] == 'playing' and row['route_id'] == 'internal' and row['axis'] == 'L0'
                 and all(row[k] == 'false' for k in ('sync_active', 'auto_home_active', 'speed_limited')),
                 f'virtual replay sample {i}: identity, clock or state mismatch')
            raw = None
            if ticks[0] <= at < ticks[-1]:
                j = bisect_right(ticks, at) - 1
                left, right = ticks[j:j + 2]
                raw = ((right - at) * positions[j] + (at - left) * positions[j + 1]) / ((right - left) * 100)
                hold = raw
                active += 1
            for expected, column in ((raw, 'raw_script_value'), (hold, 'final_value')):
                measured = float(row[column]) if row[column] else None
                peak = max(peak, maximum_error(expected, measured))
                need(peak <= 1e-6, f'virtual replay sample {i}: {column} mismatch')
            count += 1
    need(report['result'] == 'pass' and count == report['samples'] == report['rows'] and active == report['inScriptSamples'],
         'virtual replay inconsistent totals')
    return {'keys': len(ticks), 'samples': count, 'activeSamples': active, 'maxAbsError': peak,
            'scriptSha256': report['scriptSha256'], 'framesSha256': report['framesSha256']}



def inspect_live(root, script, assemblies):
    doc = json.loads(script.read_text(encoding='utf-8-sig'))
    ticks, positions = zip(*((x['at'], x['pos']) for x in doc['actions']))
    start, end = ticks[0] + 4250, ticks[-1] - 40
    reference_route = [{"sourceId": "fixture-internal", "outputIds": ["fixture-wire"],
                        "loopEnabled": False, "scriptId": "user-fixture.funscript", "scriptMatchMode": "manual"}]

    def interpolated(at):
        if at <= ticks[0]:
            return positions[0]
        if at >= ticks[-1]:
            return positions[-1]
        i = bisect_right(ticks, at)
        ratio = (at - ticks[i - 1]) / (ticks[i] - ticks[i - 1])
        return (1 - ratio) * positions[i - 1] + ratio * positions[i]

    result = {}
    for profile, enabled in (('linux', False), ('fnos-flag', True)):
        path = root / f'live-{profile}.json'
        report = json.loads(path.read_text())
        trace = root / f'live-{profile}.wire.jsonl'
        need(report['result'] == 'pass' and report['fnosProfile'] is enabled and report['gracefulShutdown'] is True
             and report['routeStart'] == report['routeEnd'] == reference_route
             and report['assemblySha256'] == assemblies and report['scriptSha256'] == sha(script)
             and report['traceSha256'] == sha(trace) and report['timeEnvelopeMs'] == [-25, 15]
             and report['comparedWindowMs'] == [start, end], f'{profile}: live scope or provenance mismatch')
        counters = ('failedFrames', 'supersededFrames', 'reconnects', 'coalescedFrames')
        need(report['targetCounters'] == dict.fromkeys(counters, 0), f'{profile}: nonzero or missing target counters')
        seen, early, outliers = 0, 0, 0
        tail = []
        times = []
        last = -math.inf
        for row in lines(trace):
            at, value = row['relativeReceiveMs'], row['l0']
            need(math.isfinite(at) and at >= last and type(value) is int and 0 <= value <= 9999,
                 f'{profile}: invalid or unordered receive record')
            last = at
            seen += 1
            early += at < ticks[0] - 25
            if at >= ticks[-1] + 80:
                tail.append(value)
            if start <= at < end:
                times.append(at)
                lo, hi = at - 25, at + 15
                extrema = (interpolated(lo), interpolated(hi), *positions[bisect_left(ticks, lo):bisect_right(ticks, hi)])
                outliers += not min(extrema) * 99.99 - 2 <= value <= max(extrema) * 99.99 + 2
        need(len(times) >= max(2, (end - start) * .099), f'{profile}: incomplete valid window')
        hz = (len(times) - 1) * 1000 / (times[-1] - times[0])
        need(99 <= hz <= 101 and early == 0 and len(tail) >= 100 and len(set(tail)) == 1
             and outliers <= max(1, len(times) // 1000), f'{profile}: timing or trajectory outside declared limits')
        expected = (seen, len(times), outliers, early, len(tail), len(set(tail)))
        fields = ('frames', 'comparedFrames', 'outOfEnvelope', 'earlyFrames', 'tailFrames', 'tailDistinctValues')
        need(tuple(report[key] for key in fields) == expected and abs(hz - report['observedHz']) <= 1e-9,
             f'{profile}: raw TCP trace did not match the reported totals')
        result[profile] = {**dict(zip(fields, expected, strict=True)), 'observedHz': hz,
                           'traceSha256': report['traceSha256']}
    return result

def audit(root, frozen, script, live=False, motion=False):
    assemblies = {name: sha(frozen / name) for name in DLLS}
    result = {'status': 'pass', 'scope': 'Linux source fixtures and virtual clock only; no Windows, real fnOS or hardware',
              'assemblySha256': assemblies, 'legacyRevision': LEGACY, 'reports': {}}
    for label in (name for name in EXPECTED if name != 'motion' or motion):
        report_path = root / f'{label}.json'
        trace = root / f'{label}.vectors.jsonl'
        report = json.loads(report_path.read_text())
        need(report['result'] == 'pass' and report['legacyRevision'] == LEGACY, f'{label}: result or legacy revision mismatch')
        field = {'encoder': 'productAssemblySha256', 'polled': 'assemblySha256'}.get(label, 'candidateAssemblySha256')
        expected_dlls = DLLS[:3] if label in ('encoder', 'polled') else DLLS[:2]
        need(report[field] == {name: assemblies[name] for name in expected_dlls}, f'{label}: frozen dependency mismatch')
        trace_sha = sha(trace)
        need(trace_sha == report['vectorsSha256' if label == 'encoder' else 'traceSha256'], f'{label}: trace hash mismatch')
        result['reports'][label] = {**inspect_rows(label, lines(trace), report.get('scenarios') if label == 'motion' else None), 'traceSha256': trace_sha, 'reportSha256': sha(report_path)}
        if label == 'polled':
            producer = root / 'polled.producer.jsonl'
            need(sha(producer) == report['producer']['traceSha256'], 'polled producer trace hash mismatch')
            result['reports'][label]['producerTicks'] = inspect_producer(producer)
    result['virtualUserFunscript'] = inspect_virtual(root / 'user-funscript', script, assemblies)
    if live:
        result['scope'] = 'Linux source fixtures, virtual clock and loopback TCP; no Windows, real fnOS or hardware'
        result['liveUserFunscript'] = inspect_live(root, script, assemblies)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for flag in ('evidence', 'frozen', 'script', 'output'):
        parser.add_argument('--' + flag, type=Path, required=True)
    parser.add_argument('--live', action='store_true', help='also verify both independent Linux TCP traces')
    parser.add_argument('--motion', action='store_true', help='also verify the 48 motion-provider scenario traces')
    args = parser.parse_args()
    try:
        result = audit(args.evidence, args.frozen, args.script, args.live, args.motion)
    except (OSError, ValueError, KeyError, TypeError) as error:
        result = {'status': 'fail', 'error': str(error)}
    args.output.write_text(json.dumps(result, indent=2, allow_nan=False) + '\n', encoding='utf-8')
    print(f"{result['status']}: {args.output}")
    return int(result['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
