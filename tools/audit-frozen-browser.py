#!/usr/bin/env python3
"""Recompute Chromium/TCP isolation and authenticated WebSocket cadence evidence."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import re

DLLS = {f'MultiFunPlayer.{part}.dll' for part in ('Application', 'Core', 'Infrastructure', 'Server')}
TOKEN = re.compile(r'[A-Z][0-9][0-9]{4}(?:I[0-9]+)?')
PHASES = ('browser-not-open', 'foreground-tab', 'background-tab', 'browser-closed')
VIEWPORTS = [(1120, 860), (393, 727)]


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def close(left, right):
    return math.isfinite(left) and math.isfinite(right) and abs(left - right) < 1e-6


def l0(line):
    fields = line.split()
    require(fields and all(TOKEN.fullmatch(x) for x in fields) and len({x[:2] for x in fields}) == len(fields),
            'malformed or duplicated TCP axis')
    values = [int(field[2:6]) for field in fields if field.startswith('L0')]
    require(len(values) == 1, 'TCP line is missing the measured L0 axis')
    return values[0]


def raw_window(raw, reported):
    lo, hi = reported['windowStartMs'], reported['windowEndMs']
    duration = (hi - lo) / 1000
    selected = [(t, v) for t, v in raw if lo <= t < hi]
    n = len(selected)
    require(lo >= 0 and duration >= 5.9 and n >= duration * 99 and close(duration, reported['seconds']),
            'incomplete browser timing window')
    gaps = [q[0] - p[0] for p, q in zip(selected, selected[1:])]
    hz = (n - 1) * 1000 / (selected[-1][0] - selected[0][0])
    maximum = max(gaps)
    # Reconstruct the exact ramp independently from the fixture periods. JS Math.round
    # rounds positive half-ties upward, unlike Python round().
    error = max(abs(v - math.floor(9999 * (.8 - .6 * abs((t / 4000) % 2 - 1)) + .5)) for t, v in selected)
    require(99 <= hz <= 101 and maximum <= 100 and error <= 150 and n == reported['frames']
            and error == reported['maxFixtureDeviationTCodeUnits'] and close(maximum, reported['maxGapMs'])
            and close(hz, reported['observedHz']), 'raw TCP violates or disagrees with a browser-window summary')
    return dict(frames=n, hz=hz, maxGapMs=maximum, maxFixtureError=error)


def browser_isolation(r, root, web):
    expected_route = [dict(sourceId='browser-internal', outputIds=['browser-wire'], scriptId='browser-route.funscript',
                           scriptMatchMode='manual', loopEnabled=False)]
    fixture = {'actions': [{'at': n * 4000, 'pos': (20, 80)[n % 2]} for n in range(46)]}
    ref = hashlib.sha256(json.dumps(fixture, separators=(',', ':')).encode()).hexdigest()
    require(r['startupRoutes'] == r['finalRoutes'] == expected_route and r['fixtureSha256'] == ref
            and r['wireTrace']['file'] == 'browser-isolation.wire.jsonl'
            and r['wireTrace']['timestampBasis'] == 'receive-chunk-monotonic' and not r['failures']
            and r['tcpConnections'] == 1 and r['malformedTcpFrames'] == 0 and 0 <= r['playRoundTripMs'] <= 40
            and set(r['finalCounters']) == {'failedFrames','coalescedFrames','supersededFrames','reconnects'}
            and not any(r['finalCounters'].values()), 'browser route, fixture or health provenance mismatch')
    require('index.html' in r['webSha256'] and len(r['webSha256']) >= 4 and all(
        name == 'index.html' or re.fullmatch(r'assets/[A-Za-z0-9_.-]+', name) for name in r['webSha256']), 'unsafe or missing Web assets')
    require(all(sha(web / name) == hash_ for name, hash_ in r['webSha256'].items()), 'frozen Web assets differ')
    trace = root / r['wireTrace']['file']
    require(sha(trace) == r['wireTrace']['sha256'], 'browser raw capture hash mismatch')
    frames = []
    with trace.open() as stream:
        for line in stream:
            row = json.loads(line)
            stamp = row['receiveMsSincePlay']
            require(math.isfinite(stamp) and (not frames or frames[-1][0] <= stamp), 'nonmonotonic browser TCP trace')
            frames.append((stamp, l0(row['line'])))
    phases = r['phases']
    require(set(phases) == set(PHASES), 'missing true browser phase')
    ordered = [phases[k] for k in PHASES]
    lo, hi = r['continuous']['windowStartMs'], r['continuous']['windowEndMs']
    require(lo <= ordered[0]['windowStartMs'] and ordered[-1]['windowEndMs'] <= hi
            and all(p['windowEndMs'] <= q['windowStartMs'] for p, q in zip(ordered, ordered[1:])), 'overlapping or uncovered phases')
    fore = phases['foreground-tab']
    hidden = phases['background-tab']
    require(all(fore[k]['visibility'] == 'visible' and fore[k]['streamClosed'] is False for k in ('before','after'))
            and 0 < fore['before']['stateFrames'] < fore['after']['stateFrames']
            and all(hidden[k]['visibility'] == 'hidden' and hidden[k]['streamClosed'] is True for k in ('before','after'))
            and hidden['before']['stateFrames'] == hidden['after']['stateFrames']
            and all(phases['browser-closed'][k]['browserProcessExited'] is True for k in ('before','after')),
            'foreground/hidden/closed state stream behavior not actually witnessed')
    return dict(continuous=raw_window(frames,r['continuous']),
                phases={name:raw_window(frames,p) for name,p in phases.items()},rawTraceSha256=sha(trace))


def cadence(rows):
    expected = [(0,1),(20,20),(50,50),('not-a-rate',100),(999,333)]
    require([(x['rawHostRate'],x['expectedHostRate']) for x in rows] == expected, 'host cadence cases differ')
    results = []
    for row in rows:
        hz = row['expectedHostRate']
        require(row['settingsTickHz'] == row['capabilitiesTickHz'] == hz, 'host rate readback differs')
        if hz < 100:
            continue
        require(row['acceptedRates'] == [1,20,50,100,333] and row['rejectedRates'] == [0,334], 'target rate bounds differ')
        w = row['window']
        samples = w['samples']
        require(w['count'] == len(samples) >= 50 and w['idleMessages'] == 0 and 4000 <= w['elapsedMs'] <= 4500
                and all(type(x['revision']) is int and 0 <= x['elapsedMs'] < w['elapsedMs'] for x in samples)
                and all(a['revision'] < b['revision'] and a['elapsedMs'] < b['elapsedMs'] for a,b in zip(samples,samples[1:])),
                'incomplete or unordered state WebSocket samples')
        span = (samples[-1]['elapsedMs'] - samples[0]['elapsedMs']) / 1000
        push, engine = (len(samples)-1)/span, (samples[-1]['revision'] - samples[0]['revision'])/span
        require(14 <= push <= 20.2 and hz*.9 <= engine <= hz*1.1 and engine > push*4
                and close(push,w['statePushHz']) and close(engine,w['engineRevisionHz']), 'state pushes follow the engine rate or report differs')
        results.append(dict(configuredEngineHz=hz, observedEngineHz=engine, observedStatePushHz=push, samples=len(samples)))
    return results


def navigation(nav, segment, index_hash):
    require(nav['webIndexSha256'] == segment['indexSha256'] == index_hash, 'browser index hash differs')
    common = lambda r: [(x['viewport']['width'],x['viewport']['height']) for x in r['views']]
    require(common(nav) == common(segment) == VIEWPORTS, 'missing desktop or mobile scope')
    click = dict(action='script-start',offsetSeconds=.25,onlyWhenBefore=True)
    changes = [('/clock/segment-loop','PUT',{'currentChapter':True}),('/clock/segment-loop','DELETE',None),
               ('/external/segment-loop','PUT',{'startSeconds':.35,'endSeconds':1.15}),('/external/segment-loop','DELETE',None)]
    for row in nav['views']:
        require(row['responses'] == [200,404,200,200] and row['stoppedWhenUnbound'] is True
                and row['sent'] == [dict(action='bookmark-name',name='书签'),click,dict(action='chapter-index',index=0),click]
                and len(row['chapterWireLines']) >= 5 and all(abs(l0(x) - 2000) <= 1 for x in row['chapterWireLines']),
                'API/loopback browser navigation control disagrees')
    for i,row in enumerate(segment['views']):
        expect = (['/api/v1/scripts/load'] if i == 0 else []) + ['/api/v1/player/play','/api/v1/player/pause']
        trace = row['trace']
        require(row['clockRequests'] == expect and trace['playPauseViaBrowser'] is trace['pollsStopClosedAndHidden'] is True
                and (trace.get('loadedInternalClockViaBrowser') is True) == (i == 0)
                and trace['internalCount'] >= 30 and trace['externalConfirmedFrames'] > 0
                and trace['externalUnconfirmedFrames'] == trace['lateAfterTimeoutFrames'] == 0
                and [(x['endpoint'],x['method'],x['body']) for x in row['requests'] if x['method'] != 'GET']
                   == [('/api/v1/runtime/routes'+route,method,body) for route,method,body in changes],
                'real browser segment/clock control not established')
    return dict(viewports=VIEWPORTS, chapterFrames=sum(len(x['chapterWireLines']) for x in nav['views']),
                confirmedExternalFrames=[x['trace']['externalConfirmedFrames'] for x in segment['views']])


def audit(root, freeze):
    server = freeze/'server'
    build = {name:sha(server/name) for name in sorted(DLLS)}
    manifest = {name:value for value,name in (line.split() for line in (freeze/'build-sha256.txt').read_text().splitlines())}
    require(all(manifest.get(f'server/{k}') == v for k,v in build.items()), 'deployment assembly hashes differ')
    hashes = {}
    def read(name, assembly='assemblySha256'):
        path = root/(name+'.json')
        r = json.loads(path.read_text())
        require(r['result'] == 'pass' and r[assembly] == build, f'{name}: wrong build or failure')
        hashes[path.name] = sha(path)
        return r
    return dict(status='pass', scope='native Linux Chromium and local software TCP/HTTP; not fnOS NAS, vendors or hardware',
                assemblySha256=build,browserIsolation=browser_isolation(read('browser-isolation'),root,server/'wwwroot'),
                websocketCadence=cadence(read('cadence-contract','assemblies')['cases']),
                navigation=navigation(read('browser-navigation'),read('browser-segment'),sha(server/'wwwroot/index.html')),
                evidenceSha256=hashes)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ('evidence','freeze','output'):
        p.add_argument('--'+name,type=Path,required=True)
    args = p.parse_args()
    try:
        result = audit(args.evidence,args.freeze)
    except (OSError,ValueError,KeyError,TypeError,IndexError,AttributeError,ZeroDivisionError) as exc:
        result = dict(status='fail',reason=str(exc))
    args.output.write_text(json.dumps(result,indent=2)+'\n')
    print(f"{result['status']}: {args.output}")
    return int(result['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
