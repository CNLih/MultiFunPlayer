#!/usr/bin/env python3
"""Replay pinned desktop navigation decisions through a published Linux server."""
import argparse
from contextlib import ExitStack
from http.server import ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import tempfile
from threading import Thread
import time

SPEC = importlib.util.spec_from_file_location('media', Path(__file__).with_name('check-independent-media-routes.py'))
media = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(media)
wire_tool, soak = media.probe, media.soak
FIXTURE = Path(__file__).with_name('ScriptNavigationParity') / 'scenario.funscript'


def require(value, reason):
    if not value:
        raise ValueError(reason)


def run(args, fnos, expected, report):
    server = args.server.resolve(strict=True)
    token, external_token = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    base = f'http://127.0.0.1:{soak.free_port()}'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-route-nav-')))
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{n.upper()}_ROOT': str(root / n) for n in ('config', 'keys', 'logs', 'scripts')})
        label = 'fnos-flag' if fnos else 'linux'
        if fnos:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        simulated = media.MediaFixture('a', 0, 1)
        tcp = stack.enter_context(socket.socket())
        tcp.bind(('127.0.0.1', 0)); tcp.listen(2); tcp.settimeout(5)
        server_fixture = stack.enter_context(ThreadingHTTPServer(('127.0.0.1', 0), simulated.handler(external_token)))
        worker = Thread(target=server_fixture.serve_forever, daemon=True)
        worker.start()
        stack.callback(server_fixture.shutdown)
        with args.output.with_suffix(f'.{label}.server.log').open('wb') as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method='GET', body=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, body)

        def attempt(source, request):
            try:
                response = api(f'runtime/routes/{source}/navigate', 'POST', request)
                return 200, response
            except RuntimeError as error:
                if match := re.search(r'HTTP (\d+):', str(error)):
                    return int(match[1]), None
                raise

        try:
            soak.wait_for_live(base, 20)
            require(api('settings')['fnosScriptAccess']['available'] is fnos and 'runtime.navigate' in api('capabilities')['commands'], 'unexpected platform or navigation capability')
            api('device-axes/L0','PUT',{'minimum':0,'maximum':1,'interpolation':'Linear','autoHomeEnabled':False})
            script_id = 'navigation.funscript'
            api('scripts','POST',{'id':script_id,'content':FIXTURE.read_text()})
            api('scripts/load','POST',{'name':'clock-guard.funscript','axis':'L0','content':{'actions':[{'at':0,'pos':5},{'at':6500,'pos':5}]}})
            api('media-sources','POST',{'id':'clock','name':'Internal','kind':'internal','endpoint':''})
            remote = api('media-sources','POST',{'id':'remote','name':'Remote','kind':'jellyfin',
                'endpoint': f'http://127.0.0.1:{server_fixture.server_port}', 'deviceId':'device-a','secretValue':external_token})
            require(remote['connected'], 'fixture media connection failed')
            for id in ('wire','remote-wire'):
                api('output-targets','POST',{'id':id,'name':id,'protocol':'tcp','endpoint':f'127.0.0.1:{tcp.getsockname()[1]}','updateRateHz':100})
            routes = [{'sourceId': id,'scriptMatchMode':'manual','scriptId':script_id,'outputIds':[out],
                       'syncOnScriptResourceChanged':False} for id,out in [('clock','wire'),('remote','remote-wire')]]
            api('runtime/routes','PUT',{'routes':routes})
            # Navigation's fixture contains R0 as well as L0. A complete R0-only
            # packet is a valid axis-selective send, not an L0 sample.
            r0_line = re.compile(rb'R0[0-9]{4}(?:I[0-9]+)?')
            internal_wire = wire_tool.Wire(stack.enter_context(tcp.accept()[0]), allow_non_l0_line=r0_line)
            remote_wire = wire_tool.Wire(stack.enter_context(tcp.accept()[0]), allow_non_l0_line=r0_line)
            require(attempt('missing', {'action':'script-start'})[0]==404
                    and attempt('clock', {'action':'chapter-name','name':'Intro','index':0})[0]==400,
                    'missing route or ambiguous selectors did not get structured rejection')
            names = {'SeekToByName':'name','SeekToByIndex':'index','SeekToNext':'next','SeekToPrev':'previous'}
            report['decisions'] = []
            for row in expected:
                api('player/seek','POST',{'positionSeconds':row['position']})
                if row['kind']=='script-start':
                    payload = {'action':'script-start','offsetSeconds':row['offset'],'onlyWhenBefore':row['gated']}
                else:
                    name = names[row['action']]
                    payload = {'action':f"{row['type'].lower()}-{name}"}
                    if name in ('index','name'):
                        payload[name] = row['selector']
                code, result = attempt('clock',payload)
                expected_status = 200 if row['seeks'] else 400 if payload.get('index',0)<0 else 404
                require(code == expected_status, f'wrong status {code}/{expected_status} for {payload}')
                got = result['positionSeconds'] if result else api('status')['positionSeconds']
                require(abs(got-(row['seeks'][0] if row['seeks'] else row['position'])) < 1e-8
                        and (result is None or result['scriptId']==script_id), f'wrong destination for {payload}')
                report['decisions'].append({'request':payload,'status':code,'expectedStatus':expected_status,'expected':row['seeks'],'observedSeconds':got})
            require(len(report['decisions']) == 60, 'pinned decisions missing')
            control_before = len(simulated.controls)
            code, remote_result = attempt('remote',{'action':'bookmark-name','name':'书签'})
            require(code==200 and remote_result['positionSeconds']==2.75 and simulated.controls[control_before:]==[2.75], 'remote navigation did not move real HTTP fixture')
            report['externalFixtureSeeks'] = simulated.controls[control_before:]
            code, local_result = attempt('clock',{'action':'chapter-name','name':'Intro'})
            require(code==200 and local_result['positionSeconds']==.8, 'live chapter seek did not acknowledge')
            wire_tool.drain(time.monotonic()+4.6,internal_wire,remote_wire)
            require(internal_wire.records and abs(internal_wire.records[-1][1]-2000)<=1 and len(remote_wire.records)>100,
                    'published TCP routes did not observe the internal chapter seek and external run')
            report['internalFinalL0'] = internal_wire.records[-1][1]
            report['remoteTcpFrames'] = len(remote_wire.records)
            report['r0OnlyTcpFrames'] = {'internal': internal_wire.other_axis_lines, 'remote': remote_wire.other_axis_lines}
            routes[0]['detachedScriptAxes'] = ['L0']
            api('runtime/routes','PUT',{'routes':routes})
            code, detached = attempt('clock',{'action':'script-start'})
            require(code==200 and detached['positionSeconds']==.1, 'detached stroke axis still drives script start')
            routes[0]['detachedScriptAxes'] = ['L0','R0']
            api('runtime/routes','PUT',{'routes':routes})
            code, _ = attempt('clock',{'action':'script-start'})
            require(code==404 and api('status')['positionSeconds']==.1, 'detached all axes still caused navigation')
            report['detachedAxisControlPassed'] = True
            api('media-sources/remote/disconnect','POST',{})
            require(attempt('remote',{'action':'bookmark-name','name':'书签'})[0]==409 and simulated.controls[control_before:]==[2.75],
                    'disconnected external source caused a second navigation seek')
            routes[0] = {'sourceId':'clock','scriptMatchMode':'global','outputIds':['wire']}
            api('runtime/routes','PUT',{'routes':routes})
            require(attempt('clock',{'action':'script-start'})[0]==409 and api('status')['positionSeconds']==.1,
                    'a global route unexpectedly issued named-script navigation')
            report['missingOrDisconnectedWereNoops'] = True
        finally:
            report['gracefulShutdown'] = soak.stop_process(process)
            require(report['gracefulShutdown'], 'isolated Linux Server did not stop cleanly')


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--server',required=True,type=Path)
    p.add_argument('--oracle',required=True,type=Path)
    p.add_argument('--output',required=True,type=Path)
    p.add_argument('--dotnet',default='dotnet')
    args=p.parse_args()
    raw=[json.loads(x) for x in args.oracle.read_text().splitlines()]
    expected=[x for x in raw if x['kind'] in ('navigation','script-start')]
    report={'result':'pass','scope':'Linux real published TCP and simulated Jellyfin HTTP; same-host fnOS flag, no NAS',
            'referenceTraceSha256':soak.sha256_file(args.oracle),'profiles':{},
            'assemblySha256':{f.name:soak.sha256_file(f) for f in args.server.resolve().parent.glob('MultiFunPlayer.*.dll')}}
    try:
        for label,flag in [('linux',False),('fnos-flag',True)]:
            run(args,flag,expected,report['profiles'].setdefault(label,{}))
    except (KeyError,AttributeError,ValueError,OSError,RuntimeError) as error:
        report.update(result='fail',error=str(error))
    args.output.write_text(json.dumps(report,indent=2,ensure_ascii=False)+'\n',encoding='utf-8')
    print(f"{report['result']}: {args.output}")
    return int(report['result']!='pass')


if __name__=='__main__':
    raise SystemExit(main())
