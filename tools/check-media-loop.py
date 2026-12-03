#!/usr/bin/env python3
"""Measure repeated media loop control through Linux and a real HTTP fixture endpoint."""
import argparse
from contextlib import ExitStack
import importlib.util
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
from threading import Thread
import time


SPEC = importlib.util.spec_from_file_location('media_routes', Path(__file__).with_name('check-independent-media-routes.py'))
media_routes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(media_routes)
soak, wire_tool = media_routes.soak, media_routes.probe


class Clip(media_routes.MediaFixture):
    def __init__(self, id, duration):
        super().__init__(id, 0, 2)
        self.duration = duration
        self.seeks = []

    def restart(self):
        with self.lock:
            self.anchors = [(time.monotonic(), 0)]

    def seek(self, requested):
        at = time.monotonic()
        previous = self.position(at)
        super().seek(requested)
        with self.lock:
            self.seeks.append({'receivedAt': at, 'requestedSeconds': requested, 'clipPositionSeconds': min(self.duration, previous)})

    def sessions(self):
        data = super().sessions()
        data[1]['NowPlayingItem']['RunTimeTicks'] = round(self.duration*10**7)
        data[1]['PlayState']['PositionTicks'] = min(data[1]['PlayState']['PositionTicks'], round(self.duration*10**7))
        return data


def analyze_loop(events, duration, speed, needed):
    threshold = duration - min(.35, duration*.5)
    nominal_wall = threshold / speed
    gaps = [b['receivedAt']-a['receivedAt'] for a, b in zip(events, events[1:])]
    plausible = all(row['requestedSeconds'] == 0 and threshold-.04 <= row['clipPositionSeconds'] <= duration for row in events)
    result = {'seeks': len(events), 'completeIntervals': len(gaps), 'thresholdMediaSeconds': threshold,
              'nominalWallPeriodSeconds': nominal_wall, 'maxWallPeriodSeconds': max(gaps, default=None),
              'minWallPeriodSeconds': min(gaps, default=None), 'allSeeksHaveValidOriginAndTarget': plausible}
    result['result'] = ('pass' if len(gaps) >= needed and plausible
                        and all(nominal_wall-.04 <= gap <= nominal_wall+.08 for gap in gaps) else 'fail')
    return result


def run(args, report):
    server = args.server.resolve(strict=True)
    report['harnessSha256'] = {p.name:soak.sha256_file(p) for p in map(Path, (__file__,media_routes.__file__,wire_tool.__file__,soak.__file__))}
    report['assemblySha256'] = {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob('MultiFunPlayer.*.dll'))}
    token, media_token = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    base = f'http://127.0.0.1:{soak.free_port()}'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-loop-')))
        env = {k:v for k,v in os.environ.items() if not k.startswith(('MFP_','TRIM_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{name.upper()}_ROOT': str(root/name) for name in ('config','keys','logs','scripts')})
        clips = (Clip('repeat', 1.4), Clip('short', .8))
        endpoints = {}
        for clip in clips:
            host = stack.enter_context(ThreadingHTTPServer(('127.0.0.1',0),clip.handler(media_token)))
            thread = Thread(target=host.serve_forever, daemon=True)
            thread.start()
            stack.callback(thread.join,2)
            stack.callback(host.shutdown)
            endpoints[clip.id] = f'http://127.0.0.1:{host.server_port}'
        listener = stack.enter_context(socket.socket())
        listener.bind(('127.0.0.1',0))
        listener.listen(1)
        listener.settimeout(5)
        with args.output.with_suffix('.server.log').open('wb') as log:
            process = subprocess.Popen([args.dotnet,str(server)], stdout=log, stderr=subprocess.STDOUT, env=env, cwd=server.parent)

        def api(path, method='GET', payload=None):
            return soak.request_json(base, '/api/v1/'+path, token, method, payload)

        def route(source, fixture, enabled=True):
            desired = {'sourceId': source, 'outputIds':['loop-tcp'], 'scriptId':fixture,
                       'scriptMatchMode':'manual', 'loopEnabled':enabled}
            api('runtime/routes','PUT',{'routes':[desired]})
            return soak.check_route(base,token,desired)

        try:
            soak.wait_for_live(base,12)
            api('device-axes/L0','PUT',{'minimum':0,'maximum':1,'interpolation':'Linear'})
            tcp = api('output-targets','POST', {'id':'loop-tcp', 'name':'Loop witness', 'protocol':'tcp', 'updateRateHz':100,
                                               'endpoint':f'127.0.0.1:{listener.getsockname()[1]}'})
            if not tcp['connected']:
                raise RuntimeError('TCP fixture did not connect')
            wire = wire_tool.Wire(stack.enter_context(listener.accept()[0]))
            for clip, count in ((clips[0],args.loops), (clips[1],args.short_loops)):
                api('runtime/routes','PUT',{'routes':[]})
                name = clip.id+'.funscript'
                content = {'actions':[{'at':0,'pos':20},{'at':round(clip.duration*1000),'pos':80}]}
                api('scripts','POST',{'id':name,'content':json.dumps(content)})
                clip.restart()
                src = api('media-sources','POST',{'id':clip.id,'name':clip.id,'kind':'jellyfin','endpoint':endpoints[clip.id],
                                                 'deviceId':f'device-{clip.id}','secretValue':media_token})
                if not src['connected'] or src['mediaState']['durationSeconds'] != clip.duration:
                    raise RuntimeError('wrong HTTP fixture duration or source is disconnected')
                bound = route(clip.id,name)
                begin = time.monotonic()
                offset = len(wire.records)
                deadline = begin + count*(clip.duration-min(.35,clip.duration*.5))/clip.speed + 8
                while time.monotonic()<deadline:
                    wire_tool.drain(min(deadline,time.monotonic()+.12),wire)
                    if len(clip.seeks) >= count+1:
                        break
                with clip.lock:
                    events = list(clip.seeks[:count+1])
                results = analyze_loop(events,clip.duration,clip.speed,count)
                report['cases'][clip.id] = dict(results, clipSeconds=clip.duration, playbackSpeed=clip.speed,
                                                routeReadback=bound, wireSamples=len(wire.records)-offset,
                                                events=events)
                if len(wire.records)-offset < 10:
                    raise RuntimeError('loop did not drive actual TCP output')
                if clip.id == 'repeat':
                    unbound = route(clip.id, name, enabled=False)
                    control_at = len(clip.seeks)
                    drain_base = len(wire.records)
                    wire_tool.drain(time.monotonic()+2, wire)
                    report['cases']['disabled'] = {
                        'result': 'pass' if len(clip.seeks) == control_at and len(wire.records) > drain_base else 'fail',
                        'additionalSeeksAfterReadback':len(clip.seeks)-control_at,
                        'wireSamples':len(wire.records)-drain_base, 'routeReadback':unbound}
                api('media-sources/'+clip.id+'/disconnect','POST',{})
            api('runtime/routes','PUT',{'routes':[]})
            source = api('media-sources','POST',{'id':'internal','name':'Internal','kind':'internal','endpoint':''})
            supports_loop = source.get('controls', {}).get('canLoop') is True
            name='internal-loop.funscript'
            content={'actions':[{'at':0,'pos':20},{'at':800,'pos':80}]}
            api('scripts','POST',{'id':name,'content':json.dumps(content)})
            bound=route('internal',name)
            api('scripts/load','POST',{'name':'internal-loop-clock.funscript','axis':'L0','content':content})
            api('player/play','POST',{})
            rows=[]
            offset=len(wire.records)
            for _ in range(36):
                wire_tool.drain(time.monotonic()+.08,wire)
                state=api('status')
                rows.append({'state':state['state'],'positionSeconds':state['positionSeconds']})
            resets=sum(b['positionSeconds']+.4<a['positionSeconds'] for a,b in zip(rows,rows[1:]))
            report['cases']['internal']={'result':'pass' if resets>=2 and supports_loop else 'fail','positions':rows,'observedResets':resets,'canLoop':supports_loop,
                                         'routeReadback':bound,'wireSamples':len(wire.records)-offset}
            off = route('internal', name, enabled=False)
            wire_tool.drain(time.monotonic()+1.25, wire)
            end = api('status')
            report['cases']['internal-disabled'] = {
                'result': 'pass' if end['state'] == 'Completed' and abs(end['positionSeconds']-.8) <= 1e-6 else 'fail',
                'endState': end['state'], 'positionSeconds': end['positionSeconds'], 'routeReadback':off}
        finally:
            report['gracefulShutdown']=soak.stop_process(process)
            if not report['gracefulShutdown']:
                raise RuntimeError('server shutdown was not graceful')


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server',type=Path,required=True)
    parser.add_argument('--output',type=Path,required=True)
    parser.add_argument('--dotnet',default='dotnet')
    parser.add_argument('--loops',type=int,default=100)
    parser.add_argument('--short-loops',type=int,default=100)
    args=parser.parse_args()
    if not all(2<=count<=200 for count in (args.loops,args.short_loops)):
        parser.error('loop counts must be from 2 to 200')
    args.output.parent.mkdir(parents=True,exist_ok=True)
    report={'scope':'whole-clip-loop-stress-native-linux-http-fixture-and-loopback-tcp','cases':{},'result':'error'}
    try:
        run(args,report)
        report['result']='pass' if all(x['result']=='pass' for x in report['cases'].values()) else 'fail'
    except (RuntimeError,OSError,ValueError,KeyError) as error:
        report['error']=str(error)
    args.output.write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
    print(f"{report['result']}: {args.output}")
    return {'pass':0,'fail':1,'error':2}[report['result']]


if __name__=='__main__':
    raise SystemExit(main())
