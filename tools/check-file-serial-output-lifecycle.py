#!/usr/bin/env python3
"""Check frozen File routing and Serial transport with isolated Linux sinks only."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import tempfile
import time
import xml.etree.ElementTree as xml

SPEC = importlib.util.spec_from_file_location('soak', Path(__file__).with_name('run-portable-soak.py'))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
PROBE = Path(__file__).with_name('LinuxSerialWireProbe') / 'Program.cs'


def require(condition, why):
    if not condition:
        raise ValueError(why)


def serial(frozen, dotnet, output):
    deps = {f'MultiFunPlayer.{part}.dll': frozen / f'MultiFunPlayer.{part}.dll' for part in ('Infrastructure', 'Application', 'Core')}
    unix_runtime = sorted(frozen.glob('runtimes/unix/lib/*/System.IO.Ports.dll'))
    require(len(unix_runtime) == 1, 'need an unambiguous Unix managed serial runtime from the frozen package')
    deps['System.IO.Ports.dll'] = unix_runtime[0]
    with tempfile.TemporaryDirectory(prefix='mfp-serial-probe-') as directory:
        root = Path(directory)
        (root / PROBE.name).write_bytes(PROBE.read_bytes())
        proj = xml.Element('Project', Sdk='Microsoft.NET.Sdk')
        props = xml.SubElement(proj, 'PropertyGroup')
        for name, value in (('OutputType', 'Exe'), ('TargetFramework', 'net10.0'), ('ImplicitUsings', 'enable'), ('NuGetAudit', 'false')):
            xml.SubElement(props, name).text = value
        refs = xml.SubElement(proj, 'ItemGroup')
        for file, source in deps.items():
            item = xml.SubElement(refs, 'Reference', Include=file.removesuffix('.dll'))
            xml.SubElement(item, 'HintPath').text = str(source)
        project, target = root / 'Probe.csproj', root / 'build'
        xml.ElementTree(proj).write(project, encoding='utf-8')
        with output.with_suffix('.serial-build.log').open('wb') as log:
            subprocess.run([dotnet, 'build', project, '-c', 'Release', '-o', target, '--nologo'],
                           check=True, timeout=80, stdout=log, stderr=subprocess.STDOUT)
        for name, source in deps.items():
            require(soak.sha256_file(source) == soak.sha256_file(target / name), f'{name} is not frozen')
        # The app normally resolves the native serial library from its RID runtime path.
        native = frozen / 'runtimes/linux-x64/native/libSystem.IO.Ports.Native.so'
        require(native.is_file(), 'frozen x64 serial native library not found')
        (target / native.name).write_bytes(native.read_bytes())
        with output.with_suffix('.serial-run.log').open('wb') as log:
            out = subprocess.run([dotnet, target / 'Probe.dll'], check=True, timeout=25, stdout=subprocess.PIPE, stderr=log)
        result = json.loads(out.stdout)
        expected = {'before': 'L03400I10\n', 'after': 'L06899I10\n'}
        require(all(result[k] == v * 32 for k, v in expected.items()), 'unexpected PTY line payload')
        require(result['faultDetected'] and result['disconnected'] and result['distinctPtys'], 'incomplete PTY fault/recovery')
        return result | {'nativeLibrarySha256': soak.sha256_file(native), 'unixSerialLibrarySha256': soak.sha256_file(unix_runtime[0]), 'framesEachConnection': 32}


def file_lifecycle(frozen, dotnet, output, fnos):
    label = 'fnos-flag' if fnos else 'linux'
    base = f'http://127.0.0.1:{soak.free_port()}'
    token = secrets.token_urlsafe(24)
    with tempfile.TemporaryDirectory(prefix='mfp-file-target-') as directory:
        root = Path(directory)
        logs = root / 'logs'
        logs.mkdir()
        destination = logs / 'capture.tcode'
        destination.mkdir()  # file-open fault on purpose; no underlying disk fault claim
        outside = root / 'outside.txt'
        outside.write_text('must stay unchanged\n')
        (logs / 'link.tcode').symlink_to(outside)
        by_id = root / 'serial-by-id'
        by_id.mkdir()
        (by_id / 'fixture-usb-id').symlink_to(root / 'non-device-placeholder')
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable',
                   MFP_SERIAL_BY_ID_ROOT=str(by_id))
        env.update({f'MFP_{n.upper()}_ROOT': str(root / n) for n in ('config', 'keys', 'logs', 'scripts')})
        if fnos:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        with output.with_suffix(f'.file-{label}.server.log').open('wb') as sink:
            proc = subprocess.Popen([dotnet, frozen / 'MultiFunPlayer.Server.dll'], cwd=frozen, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method='GET', value=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, value)

        def capture():
            raw = destination.read_bytes()
            return raw[:raw.rfind(b'\n') + 1]

        def window(seconds):
            offset = len(capture())
            time.sleep(seconds)
            frames = capture()[offset:].decode('ascii').splitlines()
            require(len(frames) >= 25 and set(frames) == {'L03400'}, f'unexpected file frames: {frames[:8]}')
            return frames

        try:
            soak.wait_for_live(base, 15)
            require(api('settings')['fnosScriptAccess']['available'] is fnos, 'wrong platform flag')
            serial_names = api('devices/serial')
            require([x['stableId'] for x in serial_names] == ['fixture-usb-id'], 'scan did not use isolated fixture root')
            shape = {'id':'file-out','name':'File','protocol':'file','endpoint':'capture.tcode','updateRateHz':100,
                     'offloadElapsedTime':True,'tcodeOutputPrecision':4}
            for path in ('../outside.txt','link.tcode'):
                try:
                    api('output-targets','POST',shape | {'endpoint':path})
                except RuntimeError as error:
                    require(re.search(r'HTTP (400|403|422):', str(error)), 'wrong structured path rejection')
                else:
                    raise ValueError('relative escape or symlink accepted by the File target')
            target = api('output-targets','POST',shape)
            require(not target['connected'] and target['lastError'], 'open fault not surfaced in target state')
            destination.rmdir()
            require(api('output-targets/file-out/connect','POST',{})['connected'], 'target did not recover after fault removal')
            def fixture(value):
                return {'actions':[{'at':0,'pos':value},{'at':60000,'pos':value}]}
            api('device-axes/L0','PUT',{'minimum':0,'maximum':1,'interpolation':'Linear','autoHomeEnabled':False})
            api('scripts','POST',{'id':'file.funscript','content':json.dumps(fixture(34))})
            api('scripts/load','POST',{'name':'guard.funscript','axis':'L0','content':fixture(5)})
            api('media-sources','POST',{'id':'clock','name':'Clock','kind':'internal','endpoint':''})
            route = {'sourceId':'clock','outputIds':['file-out'],'scriptId':'file.funscript','scriptMatchMode':'manual','loopEnabled':False}
            api('runtime/routes','PUT',{'routes':[route]}); soak.check_route(base,token,route)
            api('player/play','POST',{})
            time.sleep(4.5)
            first = window(.35)
            require(not api('output-targets/file-out/disconnect','POST',{})['connected'], 'disconnect not acknowledged')
            saved = capture()
            time.sleep(.4)
            require(capture() == saved, 'file grew when target was disconnected')
            target = api('output-targets/file-out/connect','POST',{})
            require(target['connected'] and target['reconnects']==1, 'reconnect was not recorded')
            time.sleep(.1)
            after = window(.35)
            require(capture().startswith(saved) and len(capture()) > len(saved), 'reconnect truncated or rewrote recorded file')
            wait_start = len(capture().splitlines())
            require(api('player/stop','POST',{})['state']=='Stopped', 'player stop not acknowledged')
            # Route synchronization and configured home delay are intentional
            # after stop. Use the same pre-declared 15 s settled window as A08.
            time.sleep(15)
            stopped = capture()
            settling_frames = len(stopped.splitlines()) - wait_start
            time.sleep(2)
            require(capture()==stopped and api('status')['state']=='Stopped', 'file kept growing after 15 s stop settling')
            require(outside.read_text()=='must stay unchanged\n', 'outside sentinel modified')
            soak.check_route(base,token,route)
            return {'openFaultSurfaced':True,'pathEscapeAndLinkRejected':True,'isolatedSerialDiscovery':True,
                    'beforeReconnect':first,'afterReconnect':after,'appendPreserved':True,'steadyStopSilent':True,
                    'settlingSeconds':15,'settlingFrames':settling_frames,'quietWindowSeconds':2}
        finally:
            require(soak.stop_process(proc), 'isolated host did not stop gracefully')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--frozen', required=True, type=Path)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--output', required=True, type=Path)
    args = parser.parse_args()
    frozen = args.frozen.resolve(strict=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    result = {'result':'pass','scope':'File via published HTTP; standalone actual Linux PTY for Serial; no opened hardware',
              'assemblySha256':{f.name:soak.sha256_file(f) for f in frozen.glob('MultiFunPlayer.*.dll')},
              'harnessSha256':{f.name:soak.sha256_file(f) for f in (Path(__file__),PROBE,Path(soak.__file__))}}
    try:
        result['serial'] = serial(frozen,args.dotnet,args.output)
        result['file'] = {label:file_lifecycle(frozen,args.dotnet,args.output,fnos) for label,fnos in [('linux',False),('fnos-flag',True)]}
    except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as error:
        result.update(result='fail', error=str(error))
    args.output.write_text(json.dumps(result,indent=2)+'\n')
    print(f"{result['result']}: {args.output}")
    return int(result['result']!='pass')


if __name__=='__main__':
    raise SystemExit(main())
