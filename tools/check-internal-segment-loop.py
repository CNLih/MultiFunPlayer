#!/usr/bin/env python3
"""Check named Internal segment loops on a published Linux process and real TCP receiver."""
import argparse
from contextlib import ExitStack
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import tempfile
import time

_SPEC = importlib.util.spec_from_file_location('wire_fixture', Path(__file__).with_name('check-slow-tcp-route.py'))
wire_tool = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(wire_tool)
soak = wire_tool.soak
SEGMENT = (.4, .55)


def require(condition, error):
    if not condition:
        raise ValueError(error)


def audit_capture(samples, frames, min_cycles):
    left, right = SEGMENT
    wraps = [(stamp, before, after) for (_, before), (stamp, after) in zip(samples, samples[1:])
             if before - after > .075]
    require(len(wraps) >= min_cycles, f'observed only {len(wraps)} complete wraps')
    require(all(right - .045 <= before <= right + .17 and left <= after <= left + .065
                for _, before, after in wraps), f'bad wrapping origin or destination: {wraps}')
    gaps = [b[0] - a[0] for a, b in zip(wraps, wraps[1:])]
    require(all(.105 <= gap <= .40 for gap in gaps), f'missing or doubled clock wrap: {gaps}')
    bad = [row for row in frames if not 1999 <= row[1] <= 8001]
    require(not bad, f'out-of-band or global-guard TCP values: {bad[:10]}')
    wire_counts = [sum(a[0] <= stamp < b[0] for stamp, _ in frames) for a, b in zip(wraps, wraps[1:])]
    require(len(frames) >= min_cycles * 6 and all(count >= 5 for count in wire_counts),
            f'not enough TCP output during every observed loop: {wire_counts}')
    values = [value for _, value in frames]
    # Desktop-style seek sync smooths the first laps; count real clock wraps independently.
    require(min(values) <= 2200 and max(values) - min(values) >= (2500 if min_cycles >= 100 else 25),
            'actual TCP never progressed through the segment values')
    return {'wraps': wraps, 'periodSeconds': [min(gaps, default=0), max(gaps, default=0)],
            'frames': len(frames), 'minFramesPerCompleteInterval': min(wire_counts, default=0),
            'l0Range': [min(values), max(values)]}


def run(args, report):
    server = args.server.resolve(strict=True)
    report['assemblySha256'] = {x.name: soak.sha256_file(x) for x in server.parent.glob('MultiFunPlayer.*.dll')}
    token = secrets.token_urlsafe(24)
    base = f'http://127.0.0.1:{soak.free_port()}'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-internal-loop-')))
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{name.upper()}_ROOT': str(root / name) for name in ('config', 'keys', 'logs', 'scripts')})
        if args.fnos_profile:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        listener = stack.enter_context(socket.socket())
        listener.bind(('127.0.0.1', 0)); listener.listen(1); listener.settimeout(5)
        with args.output.with_suffix('.server.log').open('wb') as log:
            proc = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method='GET', payload=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, payload)

        def expect_error(code, path, method, payload):
            try:
                api(path, method, payload)
            except RuntimeError as error:
                require(re.search(rf'HTTP {code}:', str(error)), str(error))
                return code
            raise ValueError(f'expected {code} from {method} {path}')

        try:
            soak.wait_for_live(base, 15)
            require(api('settings')['fnosScriptAccess']['available'] is args.fnos_profile, 'wrong deployment flag')
            require('runtime.segment-loop.internal' in api('capabilities')['commands'], 'missing Internal segment capability')
            api('device-axes/L0', 'PUT', {'minimum': 0, 'maximum': 1, 'interpolation': 'Linear', 'autoHomeEnabled': False})
            actions = lambda points: [{'at': ms, 'pos': pos} for ms, pos in points]
            fixture = {'actions': actions(((0, 0), (400, 20), (550, 80), (700, 100), (3200, 100))),
                       'metadata': {'chapters': [{'name': 'Bounds', 'startTime': '00:00:00.400', 'endTime': '00:00:00.550'}]}}
            # The named route must not accidentally evaluate the unrelated shared clock script.
            guard = {'actions': actions(((0, 5), (3200, 5)))}
            api('scripts', 'POST', {'id': 'bounds.funscript', 'content': json.dumps(fixture)})
            api('scripts/load', 'POST', {'axis': 'L0', 'name': 'guard.funscript', 'content': guard})
            api('media-sources', 'POST', {'id': 'clock', 'name': 'Internal', 'kind': 'internal', 'endpoint': ''})
            target = api('output-targets', 'POST', {'id': 'tcp', 'name': 'Witness', 'protocol': 'tcp', 'updateRateHz': 100,
                'endpoint': f'127.0.0.1:{listener.getsockname()[1]}'})
            require(target['connected'], 'TCP fixture did not connect')
            wire = wire_tool.Wire(stack.enter_context(listener.accept()[0]))
            route = {'sourceId': 'clock', 'scriptId': 'bounds.funscript', 'scriptMatchMode': 'manual',
                'syncOnScriptResourceChanged': False, 'outputIds': ['tcp'], 'loopEnabled': True}
            api('runtime/routes', 'PUT', {'routes': [route]})
            soak.check_route(base, token, route)
            segment = 'runtime/routes/clock/segment-loop'
            negatives = report.setdefault('negativeCases', {})
            negatives['reversed'] = expect_error(400, segment, 'PUT', {'startSeconds': .55, 'endSeconds': .4})
            negatives['outsideMedia'] = expect_error(409, segment, 'PUT', {'startSeconds': 2, 'endSeconds': 3.3})
            api('player/seek', 'POST', {'positionSeconds': .48})
            require(api(segment, 'PUT', {'currentChapter': True}) == {'active': True, 'startSeconds': .4,
                    'endSeconds': .55, 'ownerSourceId': 'clock'}, 'chapter segment activation failed')
            require(api('status')['positionSeconds'] == .4, 'activation did not seek to start')
            wire_tool.drain(time.monotonic() + .2, wire)
            start = len(wire.records)
            wall = time.monotonic()
            api('player/play', 'POST', {})
            deadline = time.monotonic() + args.cycles * .40 + 4
            samples, wraps = [], 0
            while wraps < args.cycles and time.monotonic() < deadline:
                before_request = time.monotonic()
                status = api('status')
                require(status['state'] == 'Playing', 'bounded loop unexpectedly completed or paused')
                value = status['positionSeconds']
                wraps += bool(samples and samples[-1][1] - value > .075)
                samples.append((before_request - wall, value))
                wire_tool.drain(time.monotonic() + .009, wire)
            # Persist full independent clock and TCP evidence even if a gate fails.
            rows = [(stamp - wall, val) for stamp, val in wire.records[start:]]
            trace = args.output.with_suffix('.trace.json')
            trace.write_text(json.dumps({'clock': samples, 'wire': rows}) + '\n', encoding='utf-8')
            report['traceSha256'] = soak.sha256_file(trace)
            report['observed'] = audit_capture(samples, rows, args.cycles)
            api('player/pause', 'POST', {})
            paused = api('status')
            wire_tool.drain(time.monotonic() + .35, wire)
            require(api('status')['positionSeconds'] == paused['positionSeconds'] and api(segment)['active'], 'pause caused seek or cleared the segment')
            negatives['pausePreserved'] = True
            api('player/seek', 'POST', {'positionSeconds': .60})  # Out of range, within keep-segment seek tolerance.
            require(api(segment)['active'], 'near seek did not preserve the segment')
            observer = api('output-targets', 'POST', {'id': 'observer', 'name': 'Late attachment', 'protocol': 'tcp',
                'updateRateHz': 100, 'endpoint': f'127.0.0.1:{listener.getsockname()[1]}'})
            require(observer['connected'], 'late TCP fixture did not connect')
            late = wire_tool.Wire(stack.enter_context(listener.accept()[0]))
            wire_tool.drain(time.monotonic() + .22, wire, late)
            require(not late.records, 'late global sink received an out-of-segment snapshot')
            api('player/seek', 'POST', {'positionSeconds': .43})
            wire_tool.drain(time.monotonic() + .18, wire, late)
            require(late.records and all(v == 500 for _, v in late.records), 'late sink did not receive valid global data after in-range seek')
            negatives['lateAttachmentGated'] = True
            api('media-sources', 'POST', {'id': 'other', 'name': 'Other Internal', 'kind': 'internal', 'endpoint': ''})
            api('runtime/routes', 'PUT', {'routes': [route, {**route, 'sourceId': 'other', 'outputIds': ['observer']}]})
            other = 'runtime/routes/other/segment-loop'
            require(api(other)['ownerSourceId'] == 'clock', 'shared-clock segment owner not visible')
            negatives['differentOwnerRejected'] = expect_error(409, other, 'PUT', {'startSeconds': .5, 'endSeconds': .65})
            api('runtime/routes', 'PUT', {'routes': [route]})
            require(api(segment)['active'], 'unrelated route change cleared the segment')
            api('player/seek', 'POST', {'positionSeconds': 1.8})
            require(not api(segment)['active'], 'explicit seek beyond margin did not clear')
            negatives['farSeekCleared'] = True
            api(segment, 'PUT', {'startSeconds': .4, 'endSeconds': .55})
            require(not api(segment, 'DELETE')['active'], 'clear did not remove the segment')
            negatives['deleteCleared'] = True
            api(segment, 'PUT', {'startSeconds': .4, 'endSeconds': .55})
            api('player/stop', 'POST', {})
            require(not api(segment)['active'], 'stop did not clear the segment')
            negatives['stopCleared'] = True
            api(segment, 'PUT', {'startSeconds': .4, 'endSeconds': .55})
            api('scripts/load', 'POST', {'axis': 'L0', 'name': 'replacement.funscript', 'content': guard})
            require(not api(segment)['active'], 'loading newer media did not clear the segment')
            negatives['replacementCleared'] = True
            api(segment, 'PUT', {'startSeconds': .4, 'endSeconds': .55})
            api('runtime/routes', 'PUT', {'routes': []})
            negatives['unbound'] = expect_error(404, segment, 'GET', None)
            api('runtime/routes', 'PUT', {'routes': [route]})
            require(not api(segment)['active'], 'unbound segment survived re-adding the owner')
            negatives['rebindInactive'] = True
        finally:
            if not soak.stop_process(proc):
                raise ValueError('isolated Linux process did not shut down gracefully')


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--server', type=Path, required=True)
    p.add_argument('--dotnet', default='dotnet')
    p.add_argument('--output', type=Path, required=True)
    p.add_argument('--cycles', type=int, default=100)
    p.add_argument('--fnos-profile', action='store_true')
    args = p.parse_args()
    if args.cycles < 2:
        p.error('--cycles must be at least 2')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {'status': 'fail', 'scope': 'Internal clock, actual loopback TCP; not external media, NAS or hardware',
              'profile': 'fnos-flag' if args.fnos_profile else 'linux', 'requestedCycles': args.cycles,
              'harnessSha256': soak.sha256_file(Path(__file__))}
    try:
        run(args, report)
        report['status'] = 'pass'
    except (ConnectionError, ValueError, RuntimeError, OSError, KeyError) as error:
        report['error'] = str(error)
    args.output.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(f"{report['status']}: {args.output}")
    return int(report['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
