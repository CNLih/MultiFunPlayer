#!/usr/bin/env python3
"""Exercise opt-in desktop target calibration with isolated native Linux processes."""

import argparse
import importlib.util
import json
import os
import socket
import subprocess
import tempfile
import time
from pathlib import Path

spec = importlib.util.spec_from_file_location('portable_upgrade', Path(__file__).with_name('run-portable-upgrade.py'))
upgrade = importlib.util.module_from_spec(spec)
spec.loader.exec_module(upgrade)


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(server, dotnet, platform, rollback_server=None, udp_ipv6=False, tcp_ipv6=False, apphost=None):
    canary = 'omit-test-only-legacy-credential'
    with (tempfile.TemporaryDirectory(prefix='mfp-d16-import-') as folder,
          socket.socket(socket.AF_INET6 if tcp_ipv6 else socket.AF_INET) as listener,
          socket.socket(socket.AF_INET6 if udp_ipv6 else socket.AF_INET, socket.SOCK_DGRAM) as datagrams):
        root = Path(folder)
        tcp_host = '::1' if tcp_ipv6 else '127.0.0.1'
        listener.bind((tcp_host, 0))
        listener.listen()
        listener.settimeout(.2)
        tcp_port = listener.getsockname()[1]
        endpoint = f'{tcp_host}:{tcp_port}'
        udp_host = '::1' if udp_ipv6 else '127.0.0.1'
        datagrams.bind((udp_host, 0))
        datagrams.settimeout(.2)
        udp_port = datagrams.getsockname()[1]
        source = root / 'desktop-settings.json'
        axes = {'L0': dict(Enabled=True, Minimum=.1, Maximum=.7),
                'R0': dict(Enabled=False, Minimum=.25, Maximum=.65)}
        tcp = dict(Endpoint=endpoint, AutoConnectEnabled=True, AxisSettings=axes, UpdateType=0,
                   UpdateContextSettings={'TCodeThreadFixedUpdateContext': dict(UpdateInterval=10,
                       OffloadElapsedTime=True, SendDirtyValuesOnly=False)})
        tcp['$type'] = 'MultiFunPlayer.OutputTarget.ViewModels.TcpOutputTarget, MultiFunPlayer'
        fixture = dict(ConfigVersion=43, Device=dict(SelectedDevice='Custom', Devices=[dict(Name='Custom',
                       OutputPrecision=3, Axes=[dict(Name=a, Enabled=True, DefaultValue=.5) for a in axes])]),
                       OutputTarget=dict(Items=[tcp, {**tcp, 'Endpoint': f'{canary}@{endpoint}'},
                       {**tcp, 'AxisSettings': {'L0': {**axes['L0'], 'Maximum': -1}}},
                       {**tcp, '$type': tcp['$type'].replace('Tcp', 'Udp'),
                        'Endpoint': f'{udp_host}:{udp_port}', 'AxisSettings': {**axes,
                            'L0': {**axes['L0'], 'Minimum': .3, 'Maximum': .9}}}]))
        source.write_text(json.dumps(fixture))
        initial = upgrade.sha256_file(source)
        out = root / 'config/output-targets.json'
        summary = root / 'config/migrated-configuration.json'
        port = upgrade.free_port()
        url = f'http://127.0.0.1:{port}'
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_', 'DOTNET_'))}
        env.update(ASPNETCORE_URLS=url, MFP_AUTH_TOKEN=upgrade.TOKEN, MFP_PLATFORM=platform,
                   MFP_LEGACY_CONFIG_PATH=str(source), MFP_TICK_HZ='100',
                   **{f'MFP_{item.upper()}_ROOT': str(root / item) for item in ('config','keys','scripts','logs')})

        def api(path, method='GET', body=None):
            return upgrade.request_json(url, '/api/v1/' + path, upgrade.TOKEN, method, body)

        def phase(name, import_flag, action, binary=server):
            env['MFP_LEGACY_IMPORT_OUTPUTS'] = import_flag
            command = [str(apphost)] if apphost is not None and binary == server else [dotnet, str(binary)]
            with (root / f'{name}.log').open('w') as log:
                process = subprocess.Popen(command, cwd=binary.parent, env=env,
                                           stdout=log, stderr=subprocess.STDOUT)
                try:
                    upgrade.wait_for_live(url, 10)
                    return action()
                finally:
                    check(upgrade.stop_process(process), f'{name} ungraceful stop')

        def preview():
            status = api('configuration/migration')
            check(status['state'] == 'migrated' and status['outputImportState'] == 'disabled'
                  and not out.exists() and api('output-targets') == [], 'summary mode must not apply targets')
            return upgrade.sha256_file(summary)

        def apply():
            status = api('configuration/migration')
            check(status['outputImportState'] == 'imported-review-before-connecting'
                  and status['importedOutputCount'] == 2 and len(status['outputImportWarnings']) == 2, str(status))
            targets = api('output-targets')
            check([t['id'] for t in targets] == ['desktop-tcp-1', 'desktop-udp-4'] and all(
                not t['autoConnect'] and not t['connected'] and t['enabled'] and t['updateRateHz'] == 100
                and t['tcodeOutputPrecision'] == 3 and t['offloadElapsedTime'] and not t['sendDirtyValuesOnly']
                for t in targets), str(targets))
            expected_tcp = f'[::1]:{tcp_port}' if tcp_ipv6 else endpoint
            expected_udp = f'[::1]:{udp_port}' if udp_ipv6 else f'{udp_host}:{udp_port}'
            check([t['endpoint'] for t in targets] == [expected_tcp, expected_udp], 'desktop endpoints changed incorrectly')
            check(targets[0]['tCodeAxes']['L0'] == dict(enabled=True, minimum=.1, maximum=.7)
                  and targets[0]['tCodeAxes']['R0'] == dict(enabled=False, minimum=.25, maximum=.65), 'range lost')
            check(targets[1]['tCodeAxes']['L0'] == dict(enabled=True, minimum=.3, maximum=.9), 'UDP range lost')
            return upgrade.sha256_file(out), playback_wire()

        def assert_idle():
            try:
                conn, _ = listener.accept()
            except TimeoutError:
                pass
            else:
                conn.close()
                raise RuntimeError('migration unexpectedly contacted the TCP endpoint')
            try:
                datagrams.recv(8192)
            except TimeoutError:
                pass
            else:
                raise RuntimeError('migration unexpectedly sent to the UDP endpoint')

        def playback_wire():
            assert_idle()
            api('device-axes/L0', 'PUT', dict(axis='L0', interpolation='Linear'))
            api('scripts/load', 'POST', dict(name='calibration.funscript', axis='L0',
                content=dict(actions=[dict(at=0, pos=50), dict(at=3000, pos=50)])))
            api('output-targets/desktop-tcp-1/connect', 'POST', {})
            api('output-targets/desktop-udp-4/connect', 'POST', {})
            with listener.accept()[0] as conn:
                conn.settimeout(3)
                api('player/play', 'POST', {})
                samples = []
                observed = []
                with conn.makefile('rb') as wire:
                    deadline = time.monotonic() + 3
                    while len(samples) < 20 and time.monotonic() < deadline:
                        line = wire.readline().decode('ascii').strip()
                        if len(observed) < 10:
                            observed.append(line)
                        if samples:
                            check(line == 'L0400', f'calibration changed or an extra axis was emitted: {line!r}')
                        if line == 'L0400':
                            samples.append(line)
                    check(len(samples) == 20, f'expected calibrated 400, first observed {observed}')
                udp_samples = []
                deadline = time.monotonic() + 3
                while len(udp_samples) < 20 and time.monotonic() < deadline:
                    line = datagrams.recv(8192).decode('ascii').strip()
                    if udp_samples:
                        check(line == 'L0599', f'UDP calibration changed or an extra axis was emitted: {line!r}')
                    if line == 'L0599':
                        udp_samples.append(line)
                check(len(udp_samples) == 20, 'expected calibrated 599 on UDP')
                api('player/pause', 'POST', {})
                api('output-targets/desktop-udp-4/disconnect', 'POST', {})
            # Drain play/pause packets queued by this explicit connection before starting the next phase.
            try:
                while True:
                    datagrams.recv(8192)
            except TimeoutError:
                pass
            return {'tcp': samples, 'udp': udp_samples}

        def restart():
            status = api('configuration/migration')
            check(status['state'] == 'already-present' and status['outputImportState'] == 'existing-config-preserved',
                  'persisted targets must not be overwritten')
            targets = api('output-targets')
            check(len(targets) == 2 and not any(t['connected'] for t in targets)
                  and targets[0]['name'] == 'Operator reviewed TCP', 'restart connected or replaced operator settings')
            if platform == 'fnos':
                check(api('settings')['fnosScriptAccess']['available'] is True, 'fnOS flag not recognized')

        summary_hash = phase('preview', '0', preview)
        target_hash, samples = phase('apply', '1', apply)
        edited = json.loads(out.read_text())
        edited[0]['name'] = 'Operator reviewed TCP'
        out.write_text(json.dumps(edited))
        edited_hash = upgrade.sha256_file(out)
        phase('restart', '1', restart)
        rollback_samples = None
        if rollback_server:
            def rollback():
                status = api('configuration/migration')
                targets = api('output-targets')
                check(status['state'] == 'already-present' and len(targets) == 2
                      and targets[0]['name'] == 'Operator reviewed TCP'
                      and all(not t['autoConnect'] and not t['connected'] for t in targets),
                      'old build did not load reviewed targets safely')
                return playback_wire()

            rollback_samples = phase('rollback', '0', rollback, rollback_server)
            check(rollback_samples == samples, 'rollback emitted different TCP/UDP bytes')
            phase('upgrade-again', '1', restart)
        check(initial == upgrade.sha256_file(source) and summary_hash == upgrade.sha256_file(summary)
              and edited_hash == upgrade.sha256_file(out), 'legacy source, summary, or operator target changed on restart')
        check(all(canary not in p.read_text() for p in [out, summary, *root.glob('*.log')]), 'credential was persisted')
        return dict(sourceUnchanged=True, existingFilePreserved=True, restartPreserved=True,
                    noStartupConnection=True, credentialOmitted=True, wireL0=samples["tcp"], udpWireL0=samples["udp"], rollbackWireL0=rollback_samples, outputCount=2,
                    originalSourceSha256=initial, appliedTargetsSha256=target_hash, operatorTargetsSha256=edited_hash)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, required=True)
    parser.add_argument('--rollback-server', type=Path)
    parser.add_argument('--apphost', action='store_true', help='run the adjacent Linux self-contained apphost')
    parser.add_argument('--udp-ipv6', action='store_true')
    parser.add_argument('--tcp-ipv6', action='store_true')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    server = args.server.resolve(strict=True)
    rollback_server = args.rollback_server.resolve(strict=True) if args.rollback_server else None
    apphost = None
    if args.apphost:
        runtime = json.loads(server.with_suffix('.runtimeconfig.json').read_text())['runtimeOptions']
        apphost = server.with_suffix('')
        if (not runtime.get('includedFrameworks') or not apphost.is_file() or apphost.is_symlink()
                or not os.access(apphost, os.X_OK) or (rollback_server is not None and rollback_server == server)):
            parser.error('--apphost requires an adjacent self-contained executable and a distinct optional rollback DLL')
    result = dict(scope='native Linux and same-host fnOS flag, TCP/UDP loopback only; no NAS or physical hardware',
                  build=upgrade.assembly_evidence(server),
                  executedApphost=upgrade.assembly_evidence(apphost) if apphost else None,
                  rollbackBuild=upgrade.assembly_evidence(rollback_server) if rollback_server else None,
                  udpAddressFamily="ipv6" if args.udp_ipv6 else "ipv4",
                  tcpAddressFamily="ipv6" if args.tcp_ipv6 else "ipv4", profiles={})
    for platform in ('linux','fnos'):
        try:
            result['profiles'][platform] = dict(status='pass', **run(server, args.dotnet, platform, rollback_server, args.udp_ipv6, args.tcp_ipv6, apphost))
        except Exception as error:
            result['profiles'][platform] = dict(status='fail', error=str(error))
    result['status'] = 'pass' if all(p['status'] == 'pass' for p in result['profiles'].values()) else 'fail'
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result['profiles'], indent=2))
    return int(result['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
