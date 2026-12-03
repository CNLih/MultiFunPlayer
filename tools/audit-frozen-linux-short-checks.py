#!/usr/bin/env python3
"""Audit frozen Linux TCP timing, route lifecycle and isolated wall-clock tests."""

import argparse
import hashlib
import json
import math
import re
from datetime import datetime
from pathlib import Path

ASSEMBLIES = {f'MultiFunPlayer.{part}.dll' for part in ('Application', 'Core', 'Infrastructure', 'Server')}


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def provenance(freeze, declared):
    require(declared.keys() == ASSEMBLIES, 'incomplete product assembly list')
    freeze_hashes = {path: hash_ for hash_, path in (line.split() for line in
                       (freeze / 'build-sha256.txt').read_text().splitlines())}
    for name, sha in declared.items():
        require(sha == freeze_hashes.get(f'server/{name}') == digest(freeze / 'server' / name), name)
    return declared


def a06(path, freeze):
    r = json.loads(path.read_text())
    folder = path.parent
    require((folder / 'exit-status.txt').read_text().strip() == '0', 'runner did not exit 0')
    runner_sha = digest(folder / 'runner.py')
    require((folder / 'runner-sha256.txt').read_text().split() == [runner_sha, 'runner.py']
            and runner_sha == digest(freeze / 'runner.py'), 'runner differs from frozen runner')
    sha = provenance(freeze, r['buildEvidence']['productAssemblySha256'])
    require(Path(r['server']).resolve() == (freeze / 'server/MultiFunPlayer.Server.dll').resolve()
            and r['buildEvidence']['serverAssemblySha256'] == sha['MultiFunPlayer.Server.dll'], 'server provenance')
    route = dict(sourceId='portable-soak-internal', outputIds=['portable-soak-tcp'],
                 scriptId='portable-soak-routed.funscript', scriptMatchMode='manual', loopEnabled=False)
    p, t, proc = r['routeProof'], r['tcp'], r['process']
    require(r['result'] == 'pass' and r['acceptance']['passed'] is True and not r['acceptance']['failures']
            and r['playbackPath'] == 'manual-runtime-route' and r['outputProtocol'] == 'tcp'
            and p['expected'] == route and p['startupReadback'] == p['finalReadback'] == [route]
            and p['successfulChecks'] >= 600 and p['fixtureActions'] >= 300, 'named route missing')
    duration = r['durationSeconds']
    bounds = [datetime.fromisoformat(r[key]) for key in ('playbackStartedAtUtc', 'playbackEndedAtUtc')]
    require(r['warmupSeconds'] == 60 and r['engineTickHz'] == r['updateRateHz'] == 100
            and r['minDurationSeconds'] == r['durationSecondsRequested'] == 600
            and 600 <= duration <= 601 and abs((bounds[1] - bounds[0]).total_seconds() - duration - 60) < 1,
            'wrong A06 measurement duration or rates')
    n, hz = t['validFrames'], t['observedHz']
    require(t['measurementEndBounded'] is True and t['timestampBasis'] == 'receive-chunk-monotonic'
            and t['connections'] == 1 and t['invalidFrames'] == 0 and t['error'] is None
            and 59400 <= n <= 60600 and 99 <= hz <= 101
            and t['l0Frames'] == n and t['l0Transitions'] == n - 1 and t['l0WithoutInterval'] == 0
            and p['globalClockScript'] == 'portable-soak-clock-guard.funscript' and p['globalGuardValuePercent'] == 5
            and 1999 <= t['l0Minimum'] < t['l0Maximum'] <= 8000, 'invalid routed TCP frame summary')
    span = (n - 1) / hz
    require(599 <= span <= duration and sum(t['l0IntervalMillisecondsHistogram'].values()) == n,
            'wire span or period histogram does not cover measurement')
    require(all(0 <= t[key] <= limit for key, limit in
                (('intervalAbsDeviationP95Ms', 5), ('intervalAbsDeviationP99Ms', 20), ('maxIntervalMs', 100)))
            and all(r['output'][key] == 0 for key in
                    ('coalescedFrames', 'droppedFrames', 'failedFrames', 'reconnects', 'supersededFrames'))
            and r['finalSampleCaptured'] is r['gracefulStop'] is proc['gracefulStop'] is True
            and 0 < proc['peakRssBytes'] <= 512 * 1024**2, 'timing, counters, RSS or shutdown gate failed')
    return dict(scope='A06 native Linux ten-minute receiver summary; no raw per-frame timestamps; not eight hours',
                runnerSha256=runner_sha, assemblySha256=sha, durationSeconds=duration,
                reconstructedTcpSpanSeconds=span, routeChecks=p['successfulChecks'], tcp=t, process=proc)


def d03(path, freeze):
    r = json.loads(path.read_text())
    sha = provenance(freeze, r['assemblySha256'])
    wire = path.with_suffix('.wire.jsonl')
    require(digest(wire) == r['wireSha256'] and digest(path.parent / 'libmfp-wall-jump.so') == r['wallClockLibrarySha256'],
            'wire or preload hash mismatch')
    expected_routes = [dict(sourceId=s, outputIds=outputs, scriptId=f'clock-{s}.funscript',
                            scriptMatchMode='manual', loopEnabled=False)
                       for s, outputs in (('a', ['a-copy', 'a-main']), ('b', ['b-main']))]
    require(r['result'] == 'pass' and not r['failures'] and r['gracefulShutdown'] is True
            and r['engineHz'] == r['targetRateHz'] == 100
            and r['initialRoutes'] == r['finalRoutes'] == expected_routes, 'unexpected harness state')
    targets = {t: [] for route in expected_routes for t in route['outputIds']}
    require(r['targetCounters'].keys() == targets.keys() and
            all(c == dict(failedFrames=0, coalescedFrames=0, supersededFrames=0, reconnects=0)
                for c in r['targetCounters'].values()), 'target counters are not clean')
    with wire.open() as stream:
        for raw in stream:
            row = json.loads(raw)
            entries = targets[row['target']]
            m = re.fullmatch(r'L0([0-9]{4})I[0-9]+', row['line'])
            stamp = row['elapsedSeconds']
            require(m and int(m[1]) == row['l0'] and math.isfinite(stamp)
                    and stamp >= (entries[-1][0] if entries else 0), 'invalid or unordered wire record')
            entries.append((stamp, int(m[1])))
    sources = r['sources']
    for name, speed, first, seek in [('a', 1.25, 3, 45), ('b', .5, 18, 55)]:
        s = sources[name]
        require(s['speed'] == speed and s['seekPositions'] == [seek] and len(s['anchors']) == 2
                and s['anchors'][0][1] == first and s['anchors'][1][1] == seek, 'wrong fixture anchors or seeks')
    windows, offsets = {}, []
    jumps = r['wallClockJumps']
    require([j['clockOffsetSeconds'] for j in jumps] == [3600, -3600, 0], 'wrong jump sequence')
    def witness(w, expected):
        lo, hi = w['realTimeBracket']
        mid = (lo + hi) / 2
        actual = w['serverUnixSeconds'] - mid
        require(0 <= hi - lo < 1 and abs(actual - expected) < 2
                and abs(actual - w['displacementSeconds']) < 1e-6, 'HTTP Date did not witness expected displacement')
        return mid, w['observedAtSeconds'], actual

    wall, mono, _ = witness(r['wallClockInitial'], 0)
    for i, jump in enumerate(jumps, 1):
        begin, end = jump['writeBracketSinceOrigin']
        next_wall, next_mono, actual = witness(jump['witness'], jump['clockOffsetSeconds'])
        require(mono < begin <= end <= next_mono and wall < next_wall and
                abs((next_wall - wall) - (next_mono - mono)) < .2, 'host clock progression or jump ordering')
        wall, mono = next_wall, next_mono
        offsets.append(actual)
        for kind in ('jump', 'crossing'):
            key = f'wall-{kind}-{i}'
            w = r['measurementWindows'][key]
            lo, hi = w['from'], w['until']
            require(lo < begin <= end < hi and hi - lo >= 1 and hi < min(s['anchors'][1][0] for s in sources.values())
                    and r['windows'][key].keys() == targets.keys(), 'invalid crossing or target set')
            windows[key] = {}
            for target, entries in targets.items():
                data = [(t, v) for t, v in entries if lo <= t < hi]
                require(len(data) >= (hi - lo) * 98, f'insufficient frames: {key}/{target}')
                hz = (len(data) - 1) / (data[-1][0] - data[0][0])
                gap = 1000 * max(b[0] - a[0] for a, b in zip(data, data[1:]))
                s = sources[target[0]]
                anchor, first = s['anchors'][0]
                start, slope = (15, .5) if target.startswith('a') else (75, -.5)
                error = max(abs(value - round(9999 * (start + slope * (first + s['speed'] * (t - anchor))) / 100))
                            for t, value in data)
                recorded = r['windows'][key][target]
                require(98 <= hz <= 102 and gap <= 100 and error <= 12 and recorded['frames'] == len(data)
                        and abs(recorded['observedHz'] - hz) <= 1e-6 and recorded['maxTCodeError'] == error
                        and abs(recorded['maxReceiveGapMs'] - gap) <= 1e-6, f'wire gate failed: {key}/{target}')
                windows[key][target] = dict(frames=len(data), hz=hz, maxGapMs=gap, maxTCodeError=error)
    return dict(scope='Linux isolated Kestrel process and Jellyfin protocol fixtures, not vendor service or Windows',
                assemblySha256=sha, wireSha256=digest(wire), wallClockLibrarySha256=r['wallClockLibrarySha256'],
                witnessedOffsetsSeconds=offsets, explicitSeeks={k: s['seekPositions'] for k, s in sources.items()}, windows=windows)



def d17(path, freeze):
    r = json.loads(path.read_text())
    sha = provenance(freeze, r['assemblySha256'])
    expected = [dict(sourceId=key, outputIds=[f'target-{key}'], scriptId=None,
                     scriptMatchMode=mode, loopEnabled=False) for key, mode in (('a', 'exact'), ('b', 'fuzzy'))]
    require(r['result'] == 'pass' and r['failures'] == [] and r['gracefulShutdown'] is True
            and r['fuzzyNegativeControlPassed'] is True and r['meetsD17LifecycleSize'] is True
            and r['requestedCyclesPerMode'] == 100 and r['apiDeadlineSeconds'] == 3
            and r['initialRoutes'] == r['finalRoutes'] == expected, 'lifecycle coverage or route teardown missing')
    cycles = r['cycles']
    require([row['cycle'] for row in cycles] == list(range(1, 101)), 'missing lifecycle cycles')
    for row in cycles:
        require(row['matched'] == {'a': 'a.funscript', 'b': 'Calibration Session.funscript'}
                and row['droppedBindings'] is True and row['peersClosed'] == ['a', 'b']
                and abs(row['wireL0']['a'] - 2000) <= 1 and abs(row['wireL0']['b'] - 7999) <= 1,
                'lifecycle binding, TCP plateau or teardown mismatch')
    request, concurrent = r['requestSamples'], r['concurrentListSamples']
    require(len(request) >= 1000 and len(concurrent) >= 100 and
            all(0 <= x['seconds'] <= 3 for x in request + concurrent) and
            all(x['method'] == 'GET' for x in concurrent), 'missing list concurrency or API request deadline failed')
    peak = max(x['seconds'] for x in request + concurrent) * 1000
    require(abs(r['maxApiRequestMs'] - peak) < 1e-8, 'lifecycle request maximum disagrees')
    return dict(scope='D17 exact/fuzzy lifecycle on isolated Linux fixture services; not real vendor media',
                assemblySha256=sha, cyclesPerMode=len(cycles), requestSamples=len(request) + len(concurrent),
                concurrentListRequests=len(concurrent), maxApiRequestMs=peak)


def a05(path, freeze):
    r = json.loads(path.read_text())
    sha = provenance(freeze, r['assemblySha256'])
    route = dict(sourceId='latency-internal', outputIds=['latency-tcp'], scriptId='seek-latency.funscript',
                 scriptMatchMode='manual', loopEnabled=False)
    require(r['result'] == 'pass' and r['failures'] == [] and r['gracefulShutdown'] is True
            and r['meetsExplicitSeekScenario'] is True and r['updateRateHz'] == 100 and r['p95LimitMs'] == 40
            and r['startupRouteReadback'] == r['finalRouteReadback'] == [route]
            and r['outputCounters'] == dict(failedFrames=0, coalescedFrames=0, supersededFrames=0, reconnects=0),
            'wrong seek route, rate, or counters')
    trials = r['trials']
    require(r['requestedTrials'] == len(trials) == 30, 'missing seek trials')
    for i, trial in enumerate(trials):
        old, new, expected = (2000, 7999, 30) if i % 2 == 0 else (7999, 2000, 5)
        onset, ack_to_onset = trial['requestStartToOnsetMs'], trial['responseReceiptToOnsetMs']
        require(trial['index'] == i and trial['seekPositionSeconds'] == expected and trial['finalPlateauReached'] is True
                and abs(trial['initialL0'] - old) <= 1 and abs(trial['finalL0'] - new) <= 1
                and (trial['onsetL0'] - old) * (1 if new > old else -1) > 1
                and math.isfinite(onset) and 0 <= onset <= r['trialDwellSeconds'] * 1000
                and trial['roundTripMs'] >= 0 and abs(trial['roundTripMs'] + ack_to_onset - onset) < 1e-8,
                f'seek trial {i} has wrong directed onset, plateau or clock')
    latencies = sorted(x['requestStartToOnsetMs'] for x in trials)
    p50, p95, max_ms = latencies[14], latencies[28], latencies[-1]
    require(0 <= p95 <= 40 and [r[key] for key in ('p50UpperBoundMs', 'p95UpperBoundMs', 'maxUpperBoundMs')]
            == [p50, p95, max_ms], 'seek response percentile outside budget or disagreeing with samples')
    return dict(scope='A05 explicit Internal HTTP upper bound (request to TCP onset); not remote media latency',
                assemblySha256=sha, trials=len(trials), p50UpperBoundMs=p50, p95UpperBoundMs=p95,
                maxUpperBoundMs=max_ms)


def d02(path, freeze):
    summaries = {}
    for rate in (20, 50, 100):
        report = path.parent / f'rate-{rate}.json'
        r = json.loads(report.read_text())
        sha = provenance(freeze, r['buildEvidence']['productAssemblySha256'])
        t, p = r['tcp'], r['routeProof']
        route = dict(sourceId='portable-soak-internal', outputIds=['portable-soak-tcp'],
                     scriptId='portable-soak-routed.funscript', scriptMatchMode='manual', loopEnabled=False)
        require(r['result'] == 'pass' and r['acceptance']['passed'] is True and not r['acceptance']['failures']
                and r['updateRateHz'] == rate and r['engineTickHz'] == 100 and r['outputProtocol'] == 'tcp'
                and r['playbackPath'] == 'manual-runtime-route' and r['warmupSeconds'] == 5
                and r['durationSecondsRequested'] == 60 and 60 <= r['durationSeconds'] <= 61
                and r['gracefulStop'] is r['finalSampleCaptured'] is True
                and Path(r['server']).resolve() == (freeze / 'server/MultiFunPlayer.Server.dll').resolve()
                and p['expected'] == route and p['startupReadback'] == p['finalReadback'] == [route],
                f'{rate} Hz did not demonstrate the intended route and scope')
        n, hz, coalesced = t['validFrames'], t['observedHz'], r['output']['coalescedFrames']
        require(t['measurementEndBounded'] is True and t['invalidFrames'] == 0 and t['connections'] == 1
                and t['error'] is None and t['l0Frames'] == n and t['l0WithoutInterval'] == 0
                and 1999 <= t['l0Minimum'] < t['l0Maximum'] <= 8000
                and rate * .99 <= hz <= rate * 1.01 and 59 <= (n - 1) / hz <= 60
                and all(r['output'][key] == 0 for key in ('failedFrames', 'supersededFrames', 'reconnects'))
                and r['output']['droppedFrames'] == coalesced and (coalesced > 0 if rate < 100 else coalesced == 0),
                f'{rate} Hz measured rates, finite TCP window, or decimation counters differ')
        periods = sorted((int(k), v) for k, v in t['l0IntervalMillisecondsHistogram'].items())
        fraction = sum(v for ms, v in periods if abs(ms - 1000 / rate) <= 2) / n
        require(sum(v for _, v in periods) == n and fraction >= .99
                and 0 <= t['intervalAbsDeviationP95Ms'] <= 5 and t['maxIntervalMs'] <= 100,
                f'{rate} Hz interval field or timing budget differs')
        summaries[rate] = dict(frames=n, observedHz=hz, receiveAbsDeviationP95Ms=t['intervalAbsDeviationP95Ms'],
                               periodFieldWithin2MsFraction=fraction, intentionalCoalescing=coalesced,
                               reportSha256=digest(report))
    return dict(scope='D02 native Linux 60-second TCP rate windows; 100 Hz engine, not A06 or 333 Hz',
                assemblySha256=sha, rates=summaries)


def d13(path, freeze):
    r = json.loads(path.read_text())
    sha = provenance(freeze, r['assemblySha256'])
    source_path = path.parent / 'd13-source-navigation.json'
    source = json.loads(source_path.read_text())
    segment = source['segmentCandidate']
    raw = path.parent / 'd13-source-navigation.vectors.jsonl'
    segment_raw = path.parent / 'd13-source-navigation.segment-candidate.jsonl'
    require(source['assemblySha256'] == sha and source['legacyRevision'] == 'daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1'
            and source['referenceAndCore']['traceSha256'] == digest(raw) == r['referenceTraceSha256']
            and segment['status'] == 'pass' and segment['traceSha256'] == digest(segment_raw)
            and segment['exactCycleMatches'] == 200 and segment['rows'] == 226
            and r['result'] == 'pass' and set(r['profiles']) == {'linux', 'fnos-flag'},
            'D13 source/candidate trace provenance or profile scope differs')
    expected = []
    for line in raw.read_text().splitlines():
        row = json.loads(line)
        if row['kind'] == 'navigation':
            category = row['type'].lower()
            action = {'SeekToByName': 'name', 'SeekToByIndex': 'index', 'SeekToNext': 'next', 'SeekToPrev': 'previous'}[row['action']]
            request = {'action': f'{category}-{action}'}
            if action in ('name', 'index'):
                request[action] = row['selector']
        elif row['kind'] == 'script-start':
            request = dict(action='script-start', offsetSeconds=row['offset'], onlyWhenBefore=row['gated'])
        else:
            continue
        code = 200 if row['seeks'] else 400 if request.get('index', 0) < 0 else 404
        expected.append((request, code, row['seeks'], row['seeks'][0] if row['seeks'] else row['position']))
    profiles = {}
    for name, profile in r['profiles'].items():
        require(len(profile['decisions']) == len(expected) == 60 and profile['externalFixtureSeeks'] == [2.75]
                and abs(profile['internalFinalL0'] - 2000) <= 1 and profile['remoteTcpFrames'] > 100
                and profile['detachedAxisControlPassed'] is profile['missingOrDisconnectedWereNoops']
                   is profile['gracefulShutdown'] is True and set(profile['r0OnlyTcpFrames']) == {'internal', 'remote'},
                f'{name}: missing scenario or live TCP evidence')
        for got, (request, code, seeks, time) in zip(profile['decisions'], expected, strict=True):
            require(got['request'] == request and got['status'] == got['expectedStatus'] == code
                    and got['expected'] == seeks and abs(got['observedSeconds'] - time) < 1e-8,
                    f'{name}: incorrect navigation decision')
        profiles[name] = dict(decisions=len(expected), remoteTcpFrames=profile['remoteTcpFrames'],
                              r0OnlyTcpFrames=profile['r0OnlyTcpFrames'])
    return dict(scope='D13 source trace vs native loopback navigation; not real Jellyfin or NAS',
                assemblySha256=sha, referenceSha256=digest(raw), sourceReportSha256=digest(source_path), profiles=profiles)

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('check', choices=('a05', 'a06', 'd02', 'd03', 'd13', 'd17'))
    parser.add_argument('report', type=Path)
    parser.add_argument('freeze', type=Path)
    args = parser.parse_args()
    try:
        result = globals()[args.check](args.report, args.freeze)
        result.update(status='pass', reportSha256=digest(args.report))
    except (OSError, ValueError, KeyError, TypeError, AttributeError, ZeroDivisionError) as exc:
        result = dict(status='fail', reason=str(exc))
    print(json.dumps(result, indent=2, allow_nan=False))
    return int(result['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
