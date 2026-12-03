#!/usr/bin/env python3
"""Check scriptless linked-axis motion through the published Linux HTTP/TCP path."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location('axis_wire', Path(__file__).with_name('check-script-axis-assembly.py'))
axes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(axes)
soak = axes.soak
WINDOWS = {'rising': (5., 6.), 'flat': (8.4, 9.4), 'falling': (10.5, 11.5)}


def summarize(windows):
    result = {}
    if set(windows) != set(WINDOWS):
        raise ValueError('expected all three separated windows')
    for name, rows in windows.items():
        if not 90 <= len(rows) <= 110 or any(row.keys() != {'L0', 'R0'} for row in rows):
            raise ValueError(f'{name}: missing or malformed TCP playback')
        l0, r0 = ([row[a] for row in rows] for a in ('L0', 'R0'))
        drift = max(l0) - min(l0), max(r0) - min(r0)
        if name == 'flat':
            if drift != (0, 0) or abs(l0[0] - 5999) > 1:
                raise ValueError('linked axis changed on the source plateau')
        elif (not (l0[0] < l0[-1] if name == 'rising' else l0[0] > l0[-1]) or min(drift) < 20):
            raise ValueError(f'{name}: linked axis did not visibly move with its active stroke input')
        if not all(0 <= value <= 9999 for value in r0):
            raise ValueError(f'{name}: rotation outside normalized TCode range')
        result[name] = {'frames': len(rows), 'strokeSpread': drift[0], 'rotationSpread': drift[1]}
    return result


def run(server, dotnet, output, fnos):
    name = 'fnos-flag' if fnos else 'linux'
    with tempfile.TemporaryDirectory(prefix='mfp-d09-wire-') as tmp, socket.socket() as listener:
        root = Path(tmp)
        token = secrets.token_urlsafe(24)
        base = f'http://127.0.0.1:{soak.free_port()}'
        listener.bind(('127.0.0.1', 0))
        listener.listen(1)
        listener.settimeout(5)
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{n.upper()}_ROOT': str(root / n) for n in ('config', 'scripts', 'keys', 'logs')})
        if fnos:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        log = output.with_suffix(f'.{name}.server.log')
        with log.open('wb') as sink:
            proc = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method='GET', payload=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, payload)

        try:
            soak.wait_for_live(base, 15)
            if api('settings')['fnosScriptAccess']['available'] is not fnos:
                raise ValueError('unexpected platform flag')
            api('device-axes/L0', 'PUT', {'autoHomeEnabled': False, 'interpolation': 'Linear'})
            rotation = {'autoHomeEnabled': False, 'motionProvider': 'Pattern', 'motionPattern': 'Saw',
                        'motionProviderWithoutScript': True, 'motionProviderWithAxis': 'L0'}
            api('device-axes/R0', 'PUT', rotation)
            config = next(x for x in api('device-axes') if x['axis'] == 'R0')
            if any(config.get(key) != value for key, value in rotation.items()):
                raise ValueError('effective rotation configuration did not round-trip')
            route = {'sourceId': 'clock', 'outputIds': ['wire'], 'scriptId': 'stroke.funscript',
                     'scriptMatchMode': 'manual', 'loopEnabled': False}
            api('scripts', 'POST', {'id': route['scriptId'], 'content': json.dumps({'actions': [
                {'at': at, 'pos': v} for at, v in ((0, 20), (8000, 60), (10000, 60), (22000, 20))]})})
            api('scripts/load', 'POST', {'name': 'clock-guard.funscript', 'axis': 'L0', 'content': {'actions': axes.actions(5)}})
            api('media-sources', 'POST', {'id': 'clock', 'name': 'Clock', 'kind': 'internal', 'endpoint': ''})
            target = api('output-targets', 'POST', {'id': 'wire', 'name': 'Wire', 'protocol': 'tcp',
                'endpoint': f'127.0.0.1:{listener.getsockname()[1]}', 'updateRateHz': 100, 'tcodeOutputPrecision': 4})
            if not target['connected']:
                raise ValueError('TCP connect failed')
            api('runtime/routes', 'PUT', {'routes': [route]})
            before = soak.check_route(base, token, route)
            with listener.accept()[0] as peer:
                wire = axes.AxisWire(peer)
                started = time.monotonic()
                api('player/play', 'POST', {})
                windows = {}
                for label, (lo, hi) in WINDOWS.items():
                    axes.wire_tool.drain(started + lo, wire)
                    first = len(wire.records)
                    axes.wire_tool.drain(started + hi, wire)
                    windows[label] = wire.records[first:]
                after = soak.check_route(base, token, route)
                counters = {k: api_row for k, api_row in api('output-targets')[0].items()
                            if k in ('failedFrames', 'supersededFrames', 'reconnects', 'coalescedFrames')}
                if len(counters) != 4 or any(counters.values()):
                    raise ValueError(f'bad output diagnostics: {counters}')
            return {'profile': name, 'initialRoute': before, 'finalRoute': after, 'windows': windows,
                    'summary': summarize(windows), 'outputCounters': counters}
        finally:
            if not soak.stop_process(proc):
                raise RuntimeError('test process did not stop cleanly')


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--server', required=True, type=Path)
    p.add_argument('--output', required=True, type=Path)
    p.add_argument('--dotnet', default='dotnet')
    args = p.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    server = args.server.resolve(strict=True)
    report = {'result': 'pass', 'scope': 'Linux TCP and same-host fnOS flag, no hardware or actual NAS', 'profiles': {},
              'assemblySha256': {p.name: soak.sha256_file(p) for p in server.parent.glob('MultiFunPlayer.*.dll')},
              'harnessSha256': {Path(p).name: soak.sha256_file(Path(p)) for p in
                                (__file__, axes.__file__, axes.wire_tool.__file__, soak.__file__)}}
    try:
        for name, enabled in (('linux', False), ('fnos-flag', True)):
            report['profiles'][name] = run(server, args.dotnet, args.output, enabled)
    except (OSError, RuntimeError, ValueError, KeyError) as error:
        report.update(result='fail', error=str(error))
    args.output.write_text(json.dumps(report, indent=2) + '\n')
    print(f"{report['result']}: {args.output}")
    return 0 if report['result'] == 'pass' else 1


if __name__ == '__main__':
    raise SystemExit(main())
