#!/usr/bin/env python3
"""Check desktop import against a running frozen Linux process, without real secrets."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile

SPEC = importlib.util.spec_from_file_location('soak', Path(__file__).with_name('run-portable-soak.py'))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)

# Synthetic, unprivileged canaries. Only their labels, not their values, leave the temporary roots.
CANARIES = {'directKey': 'fixture-direct-9c1d', 'endpointUserinfo': 'fixture-userinfo-511a',
            'endpointQuery': 'fixture-query-7349'}


def fixture():
    return {'ConfigVersion': 44, 'Device': {'SelectedDevice': 'TCode-0.3', 'Devices': [
        {'Name': 'Unused', 'OutputPrecision': 8}, {'Name': 'TCode-0.3', 'OutputPrecision': 3,
         'Axes': [{'Name': 'L0', 'Enabled': True, 'DefaultValue': .23}]}]},
        'OutputTarget': {'Items': [
            {'Type': 'TcpOutputTarget', 'Name': 'fixture-tcp', 'Endpoint': '127.0.0.1:9200', 'Enabled': False,
             'AxisSettings': {'L0': {'Enabled': True, 'Minimum': .21, 'Maximum': .67}},
             'UpdateType': 'PolledUpdate', 'ApiKey': CANARIES['directKey']},
            {'Type': 'WebSocketOutputTarget', 'Name': 'fixture-ws', 'Enabled': False,
             'Endpoint': f"ws://user:{CANARIES['endpointUserinfo']}@output.example.invalid/live"}]},
        'MediaSource': {'Selected': 'Jellyfin',
            'RemoteEndpoint': f"https://media.example.invalid/path?api_key={CANARIES['endpointQuery']}"},
        'ScriptRoots': ['C:\\Media\\Scripts'],
        'Script': {'SyncSettings': {'SyncDuration': 2}, 'AxisSettings': {'L0': {'AutoHomeEnabled': True, 'ScriptScale': .7}}}}


def hash_file(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def markers_in(blob):
    return sorted(name for name, value in CANARIES.items() if value.encode() in blob)


def api_snapshot(base, token):
    def api(path):
        return soak.request_json(base, '/api/v1/' + path, token)
    return {name: api(path) for name, path in (
        ('status', 'configuration/migration'), ('axes', 'device-axes'),
        ('outputs', 'output-targets'), ('media', 'media-sources'), ('settings', 'settings'))}


def profile(server, dotnet, fnos):
    with tempfile.TemporaryDirectory(prefix='mfp-desktop-import-') as name:
        root = Path(name)
        src = root / 'legacy.json'
        src.write_text(json.dumps(fixture(), ensure_ascii=False) + '\n', encoding='utf-8')
        original = hash_file(src)
        dest = root / 'config/migrated-configuration.json'
        token = secrets.token_urlsafe(24)
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(MFP_LEGACY_CONFIG_PATH=str(src), MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100')
        env.update({f'MFP_{k.upper()}_ROOT': str(root / k) for k in ('config', 'keys', 'scripts', 'logs')})
        if fnos:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        logs = []
        snapshots = []
        hashes = []
        for phase in ('import', 'restart'):
            base = f'http://127.0.0.1:{soak.free_port()}'
            log = root / f'{phase}.log'
            logs.append(log)
            with log.open('wb') as sink:
                process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, stdout=sink,
                                           stderr=subprocess.STDOUT, env=env | {'ASPNETCORE_URLS': base})
            try:
                soak.wait_for_live(base, 15)
                snapshots.append(api_snapshot(base, token))
                hashes.append(hash_file(dest))
            finally:
                if not soak.stop_process(process):
                    raise RuntimeError(f'{phase}: server did not stop normally')
        migrated = json.loads(dest.read_text())
        summary = snapshots[-1]
        l0, = [item for item in summary['axes'] if item['axis'] == 'L0']
        tcp, = [item for item in migrated['outputs'] if item['id'] == 'fixture-tcp']
        computed = {
            'profileRecognized': all(s['settings']['fnosScriptAccess']['available'] is fnos for s in snapshots),
            'migrationStates': [s['status']['state'] for s in snapshots],
            'sourceUnchanged': original == hash_file(src), 'targetUnchangedAfterRestart': hashes[0] == hashes[1],
            'sourceSha256': original, 'targetSha256': hashes[-1],
            'summarySelectionAndAxisPreserved': (migrated['schemaVersion'], migrated['sourceConfigVersion'],
                migrated['selectedDevice'], migrated['selectedDeviceOutputPrecision'], migrated['axes']) ==
                (1, 44, 'TCode-0.3', 3, [{'name': 'L0', 'enabled': True, 'defaultValue': .23}]),
            'summaryPlainEndpointAndRootPreserved': tcp['endpoint'] == '127.0.0.1:9200' and not tcp['enabled']
                and migrated['scriptRoots'] == ['C:/Media/Scripts'],
            'warnsPlaybackSettingsNotApplied': any('not applied' in x for x in migrated['warnings']),
            'unsupportedSettingsAppearInSummary': sorted(set(tcp) & {'axisSettings', 'tCodeAxes', 'tcodeAxes', 'updateType'}),
            'axisCalibrationActuallyApplied': (l0['minimum'], l0['maximum']) == (.21, .67),
            'runtimeOutputCount': len(summary['outputs']), 'runtimeMediaSourceCount': len(summary['media']),
            'canariesInStoredSummary': markers_in(dest.read_bytes()),
            'canariesInApi': markers_in(json.dumps(snapshots).encode()),
            'canariesInLogs': markers_in(b'\n'.join(f.read_bytes() for f in [*logs, *(root / 'logs').glob('*.log')])),
        }
        required = ('profileRecognized', 'sourceUnchanged', 'targetUnchangedAfterRestart',
                    'summarySelectionAndAxisPreserved', 'summaryPlainEndpointAndRootPreserved')
        computed['summaryLifecyclePassed'] = all(computed[k] for k in required) and computed['migrationStates'] == ['migrated', 'already-present']
        computed['secretOmissionPassed'] = not any(computed[k] for k in ('canariesInStoredSummary', 'canariesInApi', 'canariesInLogs'))
        computed['automaticCalibrationAndTargetMigrationPassed'] = bool(computed['runtimeOutputCount'] and computed['axisCalibrationActuallyApplied'])
        return computed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    server = args.server.resolve()
    report = {'status': 'error', 'scope': 'synthetic desktop configuration; Linux and same-host fnOS flag; no NAS',
              'reports': {}}
    try:
        report['assemblySha256'] = {p.name: hash_file(p) for p in sorted(server.parent.glob('MultiFunPlayer.*.dll'))}
        for name, fnos in [('linux', False), ('fnos-flag', True)]:
            report['reports'][name] = profile(server, args.dotnet, fnos)
        a, b = report['reports'].values()
        report['migrationBoundaryObservationsAgree'] = a == b
        required = ('summaryLifecyclePassed', 'secretOmissionPassed', 'automaticCalibrationAndTargetMigrationPassed')
        report['status'] = 'pass' if a == b and all(a[k] for k in required) else 'fail'
    except (KeyError, OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        # Sanitise diagnostics before writing a report, even if an error body echoed a fixture placeholder.
        text = str(error)
        for value in CANARIES.values():
            text = text.replace(value, '[omitted]')
        report['error'] = text
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(f"{report['status']}: {args.output}")
    return {'pass': 0, 'fail': 1, 'error': 2}[report['status']]


if __name__ == '__main__':
    raise SystemExit(main())
