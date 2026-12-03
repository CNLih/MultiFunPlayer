#!/usr/bin/env python3
"""Recheck the Linux A08 four-route 10-minute run, from raw TCP when available."""
import argparse
from collections import Counter
from datetime import datetime
import hashlib
import json
import math
import re
from pathlib import Path

BANDS = ((10, 25), (30, 45), (50, 65), (70, 85))
DLLS = {f'MultiFunPlayer.{name}.dll' for name in ('Application', 'Core', 'Infrastructure', 'Server')}
RUNNERS = {'run-multi-route-soak.py', 'run-portable-soak.py'}
SCOPE = 'native-linux-four-internal-routes-shared-clock-no-browser'


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def finite(value, low, high):
    return type(value) in (int, float) and low <= value <= high and math.isfinite(value)


def integer(value, low, high):
    return type(value) is int and low <= value <= high


def check(condition, why):
    if not condition:
        raise ValueError(why)


def wire_metrics(wire, band):
    frames = wire['validFrames']
    lo, hi = wire['l0Minimum'], wire['l0Maximum']
    check(integer(frames, 59400, 60600) and wire['invalidFrames'] == 0 and wire['connections'] == 1
          and wire['error'] is None and wire['timestampBasis'] == 'receive-chunk-monotonic',
          'wrong frame count, receiver error or timing source')
    check(wire['l0Frames'] == frames and integer(lo, band[0] * 100 - 1, band[1] * 100)
          and integer(hi, lo + 1, band[1] * 100) and integer(wire['distinctL0Values'], 2, frames)
          and integer(wire['l0Transitions'], math.ceil(.9 * (frames - 1)), frames - 1),
          'L0 was missing, stationary, or outside its assigned route band')
    histogram = wire['l0IntervalMillisecondsHistogram']
    check(isinstance(histogram, dict) and histogram and all(k.isdigit() and int(k) <= 100 and
          integer(v, 1, frames) for k, v in histogram.items()) and sum(histogram.values()) == frames
          and wire['l0WithoutInterval'] == 0, 'reported TCode I fields do not cover all measured frames')
    hz, p95, p99, gap = (wire[key] for key in ('observedHz', 'intervalAbsDeviationP95Ms',
                                                'intervalAbsDeviationP99Ms', 'maxIntervalMs'))
    check(finite(hz, 99, 101) and finite(p95, 0, 5) and finite(p99, p95, 20) and finite(gap, 0, 100),
          'rate, percentile or receive gap failed the original threshold')
    span = (frames - 1) / hz
    check(599 <= span <= 600, 'observed TCP timestamp span inconsistent with bounded 600 s window')
    return {'frames': frames, 'hz': hz, 'p95Ms': p95, 'p99Ms': p99, 'maxIntervalMs': gap,
            'wireSpanSeconds': span, 'l0Min': lo, 'l0Max': hi}


def raw_tcp(path, duration_ns=600_000_000_000, stop_ns=2_000_000_000):
    times, positions = [], []
    histogram = Counter()
    stop_count = 0
    last_stop = -1
    for number, line in enumerate(path.read_text(encoding='ascii').splitlines(), 1):
        match = re.fullmatch(r'(measure|stop)\t(\d+)\t([0-9a-f]*)', line)
        check(match is not None, f'line {number}: bad raw trace record')
        phase, offset, encoded = match.groups()
        stamp = int(offset)
        if phase == 'stop':
            check(0 <= stamp < stop_ns and stamp >= last_stop, f'line {number}: bad idle timestamp')
            stop_count += 1
            last_stop = stamp
            continue
        check(0 <= stamp < duration_ns and (not times or stamp >= times[-1]) and not stop_count,
              f'line {number}: bad or out-of-window receive timestamp')
        payload = bytes.fromhex(encoded).split()
        axes = [re.fullmatch(rb'([A-Z][0-9])([0-9]{3,8})(?:I([0-9]+))?', v) for v in payload]
        check(axes and all(axes) and len(set(v[1] for v in axes)) == len(axes), f'line {number}: malformed TCode line')
        l0 = next((v for v in axes if v[1] == b'L0'), None)
        check(l0 is not None and l0[3] is not None, f'line {number}: L0 or its interval is absent')
        times.append(stamp)
        positions.append(int(l0[2]))
        histogram[str(int(l0[3]))] += 1
    check(len(times) > 1 and times[-1] > times[0], 'not enough raw measured observations')
    deltas = [(b - a) / 1e6 for a, b in zip(times, times[1:])]
    deviations = sorted(math.ceil(abs(delta - 10) * 10) for delta in deltas)
    return {'validFrames': len(times), 'l0Frames': len(times), 'distinctL0Values': len(set(positions)),
            'l0Transitions': sum(a != b for a, b in zip(positions, positions[1:])),
            'l0IntervalMillisecondsHistogram': dict(histogram), 'l0WithoutInterval': 0,
            'l0Minimum': min(positions), 'l0Maximum': max(positions),
            'observedHz': (len(times) - 1) * 1e9 / (times[-1] - times[0]),
            'intervalAbsDeviationP95Ms': deviations[math.ceil(len(deviations) * .95) - 1] / 10,
            'intervalAbsDeviationP99Ms': deviations[math.ceil(len(deviations) * .99) - 1] / 10,
            'maxIntervalMs': max(deltas), 'settledStopLines': stop_count}


def targets_valid(state, expected, previous):
    check(state.keys() == expected, 'expected exactly four named targets in each sample')
    for id, reading in state.items():
        check(reading['connected'] is True and all(type(reading[key]) is int and reading[key] == 0 for key in
              ('coalescedFrames', 'failedFrames', 'supersededFrames', 'reconnects')),
              f'{id}: target disconnected or reported bad counters')
        value = reading['sentFrames']
        check(integer(value, previous.get(id, 0), 100_000), f'{id}: send count reversed or invalid')
        previous[id] = value


def audit(run, frozen, require_raw=False):
    report = run / 'report.json'
    code = run / 'exit-status.txt'
    if not report.is_file():
        if code.is_file():
            return {'status': 'fail', 'reason': 'terminal run without report', 'runnerExit': code.read_text().strip()}
        return {'status': 'pending', 'reason': 'no final report; verify process separately'}
    j = json.loads(report.read_text())
    check(code.read_text().strip() == '0', 'nonzero runner exit')
    check(j['result'] == 'pass' and j['failures'] == [] and j['scope'] == SCOPE
          and j['measurementCompleted'] is True and j['gracefulShutdown'] is True
          and j['meetsA08FourRouteDuration'] is True and j['durationSeconds'] == 600
          and j['warmupSeconds'] == 60 and j['updateRateHz'] == 100, 'unexpected run scope or incomplete measurement')
    assemblies = {dll: sha(frozen / dll) for dll in DLLS}
    check(j['assemblySha256'] == assemblies and j['harnessSha256'] == {p: sha(run / p) for p in RUNNERS},
          'frozen assembly or harness hash mismatch')
    total_seconds = (datetime.fromisoformat(j['endedAtUtc']) - datetime.fromisoformat(j['startedAtUtc'])).total_seconds()
    check(677 <= total_seconds <= 750, 'wall interval inconsistent with warmup, measurement and stop observation')
    expected = [{'sourceId': f'internal-{i}', 'outputIds': [f'tcp-{i}'], 'scriptId': f'band-{i}.funscript',
                 'scriptMatchMode': 'manual', 'loopEnabled': False} for i in range(1, 5)]
    check(all(j[key] == expected for key in ('routes', 'startupRouteReadback', 'finalRouteReadback')),
          'startup or final named route readback mismatch')
    ids = {x['outputIds'][0] for x in expected}
    sample_times, rss = [], []
    previous = {}
    for sample in j['samples']:
        sample_times.append(sample['elapsedSeconds'])
        rss.append(sample['rssBytes'])
        targets_valid(sample['targets'], ids, previous)
    check(len(sample_times) >= 120 and all(finite(t, 0, 670) for t in sample_times)
          and sample_times[0] < 5 and sample_times[-1] >= 660
          and all(0 < b - a <= 10 for a, b in zip(sample_times, sample_times[1:]))
          and j['routeReadbackChecks'] == len(sample_times) + 2, 'incomplete counter or route sampling')
    check(all(integer(v, 1, 512 * 2**20) for v in rss) and max(rss) == j['peakServerRssBytes'], 'RSS check failed')
    stop = j['postStop']
    check(stop['playerState'].lower() == 'stopped' and stop['settleSeconds'] >= 15 and stop['sampleIntervalSeconds'] >= 2
          and stop['before'] == stop['after'] and stop['tcpLines'] == dict.fromkeys(ids, 0), 'settled stop was not idle')
    targets_valid(stop['after'], ids, previous)
    check(j['tcp'].keys() == ids and j['fixtures'].keys() == {x['scriptId'] for x in expected}, 'missing wire or fixtures')
    raw = j.get('rawTcpTraces')
    check(not require_raw or isinstance(raw, dict), 'raw traces are required')
    if raw is not None:
        check(isinstance(raw, dict) and raw.keys() == ids and j['rawTraceFormat'] == 'phase-tab-relative-receive-ns-tab-line-hex-v1',
              'missing or unexpected raw TCP traces')
    result = {}
    for i, band in enumerate(BANDS, 1):
        fixture = j['fixtures'][f'band-{i}.funscript']
        span = 670_000  # startup+measurement+extra guard time in milliseconds
        payload = json.dumps({'actions': [{'at': t, 'pos': band[n % 2]}
            for n, t in enumerate(range(0, span + 2000, 2000))]}, separators=(',', ':')).encode()
        check(fixture['l0BandPercent'] == list(band) and fixture['sha256'] == hashlib.sha256(payload).hexdigest(),
              f'bad fixture for band {i}')
        target = f'tcp-{i}'
        wire = j['tcp'][target]
        result[target] = wire_metrics(wire, band)
        if raw is not None:
            entry = raw[target]
            trace = run / f'report.{target}.wire.tsv'
            check(entry['file'] == trace.name and entry['sha256'] == sha(trace), f'{target}: raw trace provenance mismatch')
            observed = raw_tcp(trace)
            check(observed.pop('settledStopLines') == 0 and entry['records'] == observed['validFrames']
                  and all(observed[k] == wire[k] for k in observed), f'{target}: raw frames did not match aggregate')
            result[target]['rawTraceSha256'] = entry['sha256']
    basis = 'independent raw TCP receive-chunk timestamps and exact lines' if raw is not None else 'frozen harness aggregates, not raw TCP timestamps'
    return {'status': 'pass', 'scope': SCOPE, 'metricsSource': basis,
            'reportSha256': sha(report), 'assemblySha256': assemblies, 'routeChecks': j['routeReadbackChecks'],
            'sampledPeakRssMiB': max(rss) / 2**20, 'settledStopLines': stop['tcpLines'], 'targets': result}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--run', required=True, type=Path)
    p.add_argument('--frozen', required=True, type=Path, help='server directory')
    p.add_argument('--output', required=True, type=Path)
    p.add_argument('--require-raw', action='store_true')
    args = p.parse_args()
    try:
        result = audit(args.run, args.frozen, args.require_raw)
    except (KeyError, OSError, ValueError, TypeError) as error:
        result = {'status': 'fail', 'reason': str(error)}
    args.output.write_text(json.dumps(result, indent=2, sort_keys=True, allow_nan=False) + '\n', encoding='utf-8')
    print(f"{result['status']}: {args.output}")
    return {'pass': 0, 'fail': 1, 'pending': 2}[result['status']]


if __name__ == '__main__':
    raise SystemExit(main())
