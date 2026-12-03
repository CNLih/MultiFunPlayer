#!/usr/bin/env python3
"""Check a supplied one-axis linear Funscript through a real Linux routed TCP stream."""
import argparse
from bisect import bisect_left, bisect_right
from datetime import datetime, timezone
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location('slow_tcp', Path(__file__).with_name('check-slow-tcp-route.py'))
probe = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(probe)
soak = probe.soak


def input_track(fixture):
    doc = json.loads(fixture.read_text(encoding='utf-8-sig'))
    points = [(row['at'], row['pos']) for row in doc['actions']]
    if (doc.get('axes') or doc.get('inverted', False) or doc.get('range', 100) != 100
            or len(points) < 2 or any(type(at) is not int or type(pos) is not int or at < 0 or not 0 <=pos<=100 for at,pos in points)
            or any(a[0]>=b[0] for a,b in zip(points,points[1:]))):
        raise ValueError('expected one axis with strictly increasing integer actions and no extra mapping')
    return tuple(zip(*points))


def linear(ts, values, at):
    i = min(len(ts)-2, max(0,bisect_right(ts,at)-1))
    part = max(0,min(1,(at-ts[i])/(ts[i+1]-ts[i])))
    return values[i]+(values[i+1]-values[i])*part


def envelope(ts, values, low, high):
    candidates = [linear(ts,values,low),linear(ts,values,high),*values[bisect_left(ts,low):bisect_right(ts,high)]]
    return min(candidates)*99.99-2,max(candidates)*99.99+2


def run(args, report):
    server=args.server.resolve(strict=True)
    ts, points=input_track(args.script)
    if ts[0]<100 or ts[-1]-ts[0]<5000 or ts[-1]>600000:
        raise ValueError('requires a delayed script with at least 5 s of valid values and a runtime under 10 min')
    report.update(scriptSha256=soak.sha256_file(args.script), actions=len(ts), firstActionMs=ts[0], lastActionMs=ts[-1],
        assemblySha256={p.name:soak.sha256_file(p) for p in sorted(server.parent.glob('MultiFunPlayer.*.dll'))})
    token=secrets.token_urlsafe(24)
    base=f'http://127.0.0.1:{soak.free_port()}'
    with tempfile.TemporaryDirectory(prefix='mfp-live-track-') as tmp, socket.socket() as listener:
        root=Path(tmp)
        env={k:v for k,v in os.environ.items() if not k.startswith(('MFP_','TRIM_'))}
        env.update(ASPNETCORE_URLS=base,MFP_AUTH_TOKEN=token,MFP_TICK_HZ='100',MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{key.upper()}_ROOT':str(root/key) for key in ('config','scripts','keys','logs')})
        if args.fnos_profile:
            env.update(MFP_PLATFORM='fnos',MFP_FNOS_SYSTEM_VERSION='profile-test')
        listener.bind(('127.0.0.1',0)); listener.listen(1); listener.settimeout(5)
        with args.output.with_suffix('.server.log').open('wb') as log:
            proc=subprocess.Popen([args.dotnet,str(server)],cwd=server.parent,env=env,stdout=log,stderr=subprocess.STDOUT)

        def api(path,method='GET',body=None):
            return soak.request_json(base,'/api/v1/'+path,token,method,body)

        try:
            soak.wait_for_live(base,20)
            if api('settings')['fnosScriptAccess']['available'] is not args.fnos_profile:
                raise RuntimeError('effective platform profile differs from the request')
            api('device-axes/L0','PUT',{'minimum':0,'maximum':1,'interpolation':'Linear','autoHomeEnabled':False})
            script_id='user-fixture.funscript'
            text=args.script.read_text(encoding='utf-8-sig')
            if api('scripts','POST',{'id':script_id,'content':text})['id']!=script_id or api('scripts/'+script_id)['content']!=text:
                raise RuntimeError('uploaded script does not round-trip')
            source=api('media-sources','POST',{'id':'fixture-internal','name':'Fixture Internal','kind':'internal','endpoint':''})
            target=api('output-targets','POST',{'id':'fixture-wire','name':'Fixture TCP','protocol':'tcp','updateRateHz':100,
                       'endpoint':f'127.0.0.1:{listener.getsockname()[1]}'})
            if not source['connected'] or not target['connected']:
                raise RuntimeError('source or TCP target not connected')
            expected={'sourceId':source['id'],'outputIds':[target['id']],'scriptId':script_id,'scriptMatchMode':'manual','loopEnabled':False}
            api('runtime/routes','PUT',{'routes':[expected]})
            report['routeStart']=soak.check_route(base,token,expected)
            guard='fixture-clock-guard.funscript'
            api('scripts/load','POST',{'name':guard,'axis':'L0','content':{'actions':[{'at':0,'pos':5},{'at':ts[-1]+15000,'pos':5}]}})
            with listener.accept()[0] as receiver:
                wire=probe.Wire(receiver)
                begin=time.monotonic()
                started=api('player/play','POST',{})
                end=time.monotonic()
                if started['state']!='Playing' or started['script']!=guard or end-begin>.04:
                    raise RuntimeError('invalid start acknowledgement or clock bracket >40 ms')
                origin=(begin+end)/2
                report['playRequestBracketMs']=(end-begin)*1000
                deadline=origin+ts[-1]/1000+1.5
                while time.monotonic()<deadline:
                    probe.drain(min(deadline,time.monotonic()+10),wire)
                    # No HTTP observations inside the receiver timing loop.
                    print(f'{len(wire.records)} received',flush=True)
                report['routeEnd']=soak.check_route(base,token,expected)
                status=api('status')
                if status['state']!='Playing' or status['script']!=guard:
                    raise RuntimeError('independent global clock guard stopped during capture')
                final=api('output-targets')[0]
                report['targetCounters']={key:final[key] for key in ('failedFrames','supersededFrames','reconnects','coalescedFrames')}
                actual=[((clock-origin)*1000,value) for clock,value in wire.records]
                trace=args.output.with_suffix('.wire.jsonl')
                with trace.open('w',encoding='utf-8') as capture:
                    for at,value in actual:
                        capture.write(json.dumps({'relativeReceiveMs':at,'l0':value})+'\n')
                # The default 4 s startup sync is recorded in the trace. Its
                # motion is not compared to an instantaneous linear oracle.
                start_ms,end_ms=ts[0]+4250,ts[-1]-40
                checked=[]; anomalies=[]
                for at,value in actual:
                    if start_ms<=at<end_ms:
                        checked.append(at)
                        low,high=envelope(ts,points,at-25,at+15)
                        if not low<=value<=high:
                            anomalies.append({'relativeReceiveMs':at,'l0':value,'min':low,'max':high})
                tail=[value for at,value in actual if at>=ts[-1]+80]
                early=sum(at<ts[0]-25 for at,_ in actual)
                hz=(len(checked)-1)*1000/(checked[-1]-checked[0]) if len(checked)>1 else 0
                report.update(frames=len(actual),comparedFrames=len(checked),outOfEnvelope=len(anomalies),examples=anomalies[:10],
                    earlyFrames=early,tailFrames=len(tail),tailDistinctValues=len(set(tail)),observedHz=hz,
                    comparedWindowMs=[start_ms,end_ms],timeEnvelopeMs=[-25,15],traceSha256=soak.sha256_file(trace))
                if (early or len(tail)<100 or len(set(tail))!=1 or not 99<=hz<=101
                        or len(checked)<(end_ms-start_ms)*.099 or len(anomalies)>max(1,len(checked)//1000)
                        or any(report['targetCounters'].values())):
                    raise RuntimeError('wire records did not meet one or more declared timing or axis thresholds')
        finally:
            report['gracefulShutdown']=soak.stop_process(proc)
            if not report['gracefulShutdown']:
                raise RuntimeError('server shutdown was not graceful')


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ('server','script','output'):
        parser.add_argument('--'+name,type=Path,required=True)
    parser.add_argument('--fnos-profile',action='store_true')
    parser.add_argument('--dotnet',default='dotnet')
    args=parser.parse_args()
    args.output.parent.mkdir(parents=True,exist_ok=True)
    report={'scope':'native-linux-real-TCP-with-user-fixture-switch-only','fnosProfile':args.fnos_profile,
            'startedAtUtc':datetime.now(timezone.utc).isoformat()}
    try:
        run(args,report)
        report['result']='pass'
    except (RuntimeError,OSError,ValueError,KeyError) as error:
        report.update(result='fail',error=str(error))
    report['endedAtUtc']=datetime.now(timezone.utc).isoformat()
    args.output.write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
    print(f"{report['result']}: {args.output}")
    return 0 if report['result']=='pass' else 1


if __name__=='__main__':
    raise SystemExit(main())
