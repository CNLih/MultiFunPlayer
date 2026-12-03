#!/usr/bin/env python3
"""Actual Linux HTTP polling/seek and TCP output for a segment; remote player is a fixture."""
import argparse
from contextlib import ExitStack
from http.server import ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
from threading import Thread
import time

SPEC = importlib.util.spec_from_file_location('media', Path(__file__).with_name('check-independent-media-routes.py'))
media = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(media)
soak, wire_tool = media.soak, media.probe
START, END = .35, 1.15


class ObservedFixture(media.MediaFixture):
    def __init__(self):
        super().__init__('external', 2.45, 1)
        self.pending = True
        self.ledger = []
        self.paused = False

    def seek(self, position):
        now = time.monotonic()
        with self.lock:
            applied = not self.pending
            self.ledger.append((now, position, applied))
            if applied:
                self.anchors.append((now, position))

    def set_hold(self, hold, move=None):
        with self.lock:
            self.pending = hold
            if move is not None:
                self.anchors.append((time.monotonic(), move))

    def pause_at(self, position):
        with self.lock:
            self.speed = 0
            self.paused = True
            self.anchors.append((time.monotonic(), position))

    def sessions(self):
        data = super().sessions()
        with self.lock:
            data[1]['PlayState']['IsPaused'] = self.paused
            data[1]['PlayState']['PlaybackRate'] = 1
        return data

    def controls_snapshot(self):
        with self.lock:
            return list(self.ledger)


def require(value, error):
    if not value:
        raise ValueError(error)


def capture(args, report):
    server = args.server.resolve(strict=True)
    report['assemblySha256'] = {dll.name: soak.sha256_file(dll) for dll in server.parent.glob('MultiFunPlayer.*.dll')}
    token, secret = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    fixture = ObservedFixture()
    base = f'http://127.0.0.1:{soak.free_port()}'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-observed-segment-')))
        host = stack.enter_context(ThreadingHTTPServer(('127.0.0.1', 0), fixture.handler(secret, "X-Emby-Token" if args.kind == "emby" else "X-MediaBrowser-Token")))
        worker = Thread(target=host.serve_forever, daemon=True)
        worker.start()
        stack.callback(host.shutdown)
        listener = stack.enter_context(socket.socket())
        listener.bind(('127.0.0.1', 0)); listener.listen(1); listener.settimeout(5)
        env = {key: value for key, value in os.environ.items() if not key.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{name.upper()}_ROOT': str(root / name) for name in ('config', 'scripts', 'keys', 'logs')})
        if args.fnos_profile:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        with args.output.with_suffix('.server.log').open('wb') as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(endpoint, method='GET', payload=None):
            return soak.request_json(base, f'/api/v1/{endpoint}', token, method, payload)

        def wait(check, timeout):
            until = time.monotonic() + timeout
            while time.monotonic() < until:
                result = check()
                if result:
                    return result
                wire_tool.drain(time.monotonic() + .035, wire)
            raise ValueError('condition timed out waiting for remote or TCP evidence')

        try:
            soak.wait_for_live(base, 15)
            require(api('settings')['fnosScriptAccess']['available'] is args.fnos_profile, 'wrong platform profile')
            require('runtime.segment-loop.observed-http' in api('capabilities')['commands'], 'missing observed capability')
            api('device-axes/L0', 'PUT', {'minimum': 0, 'maximum': 1, 'interpolation': 'Linear', 'autoHomeEnabled': False})
            def actions(points):
                return {'actions': [{'at': at, 'pos': pos} for at, pos in points]}
            routed_script = actions([(0, 0), (350, 24), (1150, 76), (1500, 100), (100000, 100)])
            routed_script['metadata'] = {'bookmarks': [{'name': 'Exact margin', 'time': '00:00:03.150'}]}
            api('scripts', 'POST', {'id': 'external.funscript', 'content': json.dumps(routed_script)})
            api('scripts/load', 'POST', {'axis': 'L0', 'name': 'independent.funscript', 'content': actions([(0, 6), (210000, 6)])})
            api('media-sources', 'POST', {'id': 'internal', 'name': 'Internal', 'kind': 'internal', 'endpoint': ''})
            remote = api('media-sources', 'POST', {'id': 'external', 'kind': args.kind, 'name': 'External',
                'endpoint': f'http://127.0.0.1:{host.server_port}', 'deviceId': 'device-external', 'secretValue': secret})
            require(remote['connected'], 'remote fixture failed to connect')
            api('output-targets', 'POST', {'id': 'fixed', 'name': 'Fixed TCP', 'protocol': 'tcp', 'updateRateHz': 100,
                'endpoint': f'127.0.0.1:{listener.getsockname()[1]}'})
            api('output-targets', 'POST', {'id': 'independent', 'name': 'Independent clock', 'protocol': 'file', 'endpoint': 'test.tcode'})
            wire = wire_tool.Wire(stack.enter_context(listener.accept()[0]))
            routes = [{'sourceId': 'external', 'outputIds': ['fixed'], 'scriptMatchMode': 'manual',
                        'scriptId': 'external.funscript', 'syncOnScriptResourceChanged': False, 'loopEnabled': True},
                       {'sourceId': 'internal', 'outputIds': ['independent'], 'scriptMatchMode': 'global'}]
            api('runtime/routes', 'PUT', {'routes': routes})
            segment = 'runtime/routes/external/segment-loop'
            api('player/play', 'POST', {})
            wait(lambda: len(wire.records) > 5, 5)
            api(segment, 'PUT', {'startSeconds': START, 'endSeconds': END})
            wait(lambda: fixture.controls_snapshot(), 5)
            wait(lambda: api(segment)['phase'] == 'awaiting-observation', 5)
            wire_tool.drain(time.monotonic() + .22, wire)
            def independent():
                return next(t['sentFrames'] for t in api('output-targets') if t['id'] == 'independent')
            n, count = len(wire.records), independent()
            wire_tool.drain(time.monotonic() + .8, wire)
            require(n == len(wire.records) and independent() - count >= 10 and len(fixture.controls_snapshot()) == 1,
                    'HTTP success without clock evidence leaked output, stalled sibling, or caused duplicate commands')
            report['acceptedButUnconfirmed'] = {'wireFrames': len(wire.records) - n, 'independentFrames': independent() - count}
            witness = time.monotonic()
            fixture.set_hold(False, START)
            wait(lambda: api(segment)['phase'] == 'running', 5)
            wait(lambda: len(fixture.controls_snapshot()) >= args.cycles + 1, args.cycles * 1.45 + 5)
            fixture.set_hold(True)
            wait(lambda: any(not applied for _, _, applied in fixture.controls_snapshot()[1:]), 4)
            ledger = fixture.controls_snapshot()
            applied = [stamp for stamp, target, command_applied in ledger[1:] if command_applied and target == START]
            rows = [(stamp - witness, position) for stamp, position in wire.records[n:]]
            windows = [sum(a - witness <= stamp < b - witness for stamp, _ in rows) for a, b in zip(applied, applied[1:])]
            periods = [b-a for a,b in zip(applied, applied[1:])]
            trace = args.output.with_suffix('.trace.json')
            trace.write_text(json.dumps({'controls': [(t - witness, p, did) for t,p,did in ledger], 'wire': rows}) + '\n', encoding='utf-8')
            report['traceSha256'] = soak.sha256_file(trace)
            report['cycles'] = {'confirmedLoopSeeks': len(applied), 'wireFrames': len(rows),
                'periodS': [min(periods, default=0), max(periods, default=0)], 'minWireFramesPerCompleteInterval': min(windows, default=0)}
            require(len(applied) >= args.cycles and len(windows) >= args.cycles - 1 and min(windows) >= 5,
                    'not enough independently observed loop seeks and TCP output windows')
            require(all(.75 <= gap <= 1.25 for gap in periods), 'missed or repeated loop command')
            require(all(2399 <= v <= 7601 for _, v in rows), 'outside segment values entered fixed TCP output')
            wire_tool.drain(time.monotonic() + .22, wire)
            n = len(wire.records)
            wait(lambda: api(segment)['phase'] == 'faulted', 5)
            fixture.set_hold(False, START)
            wire_tool.drain(time.monotonic() + .7, wire)  # Predecessor reaches its target too late.
            require(n == len(wire.records) and api(segment)['phase'] == 'faulted', 'late observation reopened a faulted segment')
            require(len(ledger) == len(fixture.controls_snapshot()), 'automatic retry after timeout')
            api(segment, 'DELETE')
            wait(lambda: len(wire.records) > n, 5)
            report['timeoutNoOutputOrRetry'] = True
            report['clearRestoredPublication'] = True
            if args.manual_seeks:
                fixture.pause_at(1.35)
                def remote_paused():
                    state = next(x for x in api('media-sources') if x['id'] == 'external')['mediaState']
                    return state and not state['playing'] and state['positionSeconds'] == 1.35
                wait(remote_paused, 4)
                api(segment, 'PUT', {'startSeconds': 1.35, 'endSeconds': 2.15})
                wait(lambda: api(segment)['phase'] == 'running', 4)
                results = report['manualSeeks'] = []
                manual_witnesses = []

                def explicit(target, within_range, clears=False, bookmark=False):
                    fixture.set_hold(True)
                    previous = len(fixture.controls_snapshot())
                    if bookmark:
                        moved = api('runtime/routes/external/navigate', 'POST', {'action': 'bookmark-name', 'name': 'Exact margin'})
                        require(moved['positionSeconds'] == target, 'named navigation selected the wrong media time')
                    else:
                        api('media-sources/external/seek', 'POST', {'positionSeconds': target})
                    require(len(fixture.controls_snapshot()) == previous + 1
                            and fixture.controls_snapshot()[-1][1:] == (target, False), 'manual seek not sent exactly once')
                    wait(lambda: api(segment)['phase'] == 'awaiting-observation', 4)
                    wire_tool.drain(time.monotonic() + .17, wire)
                    old_count = len(wire.records)
                    quiet_from = time.monotonic()
                    wire_tool.drain(quiet_from + .62, wire)
                    require(len(wire.records) == old_count and api(segment)['phase'] == 'awaiting-observation',
                            'manual command response published before independent telemetry')
                    phase_before = api(segment)['phase']
                    applied_at = time.monotonic()
                    fixture.set_hold(True, target)
                    if clears:
                        wait(lambda: not api(segment)['active'] and len(wire.records) > old_count, 4)
                        require(all(v == 9999 for _, v in wire.records[old_count:]), 'released route did not use confirmed target')
                    else:
                        wait(lambda: api(segment)['phase'] == 'running', 4)
                        if within_range:
                            wait(lambda: len(wire.records) > old_count, 4)
                        else:
                            wire_tool.drain(time.monotonic() + .2, wire)
                            require(len(wire.records) == old_count, 'near but out-of-segment paused seek emitted TCP')
                    results.append({'target': target, 'cleared': clears, 'destination': 'bookmark' if bookmark else 'direct',
                                    'preConfirmationFrames': 0, 'postConfirmationFrames': len(wire.records)-old_count})
                    manual_witnesses.append({'target': target, 'acceptedCommandAt': fixture.controls_snapshot()[-1][0],
                        'quietStart': quiet_from, 'appliedAt': applied_at, 'before': phase_before, 'after': api(segment),
                        'wire': wire.records[old_count:]})

                explicit(1.65, True)
                explicit(3.14, False)
                # An unchanged but very close sample at 3.14 must not prove the clearing margin.
                explicit(3.15, False, clears=True, bookmark=True)
                manual_trace = args.output.with_suffix('.manual-trace.json')
                manual_trace.write_text(json.dumps(manual_witnesses) + '\n', encoding='utf-8')
                report['manualTraceSha256'] = soak.sha256_file(manual_trace)
        finally:
            if not soak.stop_process(process):
                raise ValueError('isolated published process did not shut down gracefully')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--cycles', type=int, default=100)
    parser.add_argument('--kind', choices=('jellyfin', 'emby'), default='jellyfin')
    parser.add_argument('--fnos-profile', action='store_true')
    parser.add_argument('--manual-seeks', action='store_true', help='also exercise held direct and bookmark seek tolerance')
    args = parser.parse_args()
    if args.cycles < 2: parser.error('--cycles must be at least 2')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {'status': 'fail', 'scope': 'real Linux HTTP/TCP; protocol fixture, not vendor, NAS or hardware', 'kind': args.kind,
              'profile': 'fnos-flag' if args.fnos_profile else 'linux', 'requestedCycles': args.cycles,
              'harnessSha256': soak.sha256_file(Path(__file__))}
    try:
        capture(args, report)
        report['status'] = 'pass'
    except (ValueError, RuntimeError, OSError, KeyError) as error:
        report['error'] = str(error)
    args.output.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(f"{report['status']}: {args.output}")
    return int(report['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
