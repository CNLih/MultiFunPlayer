#!/usr/bin/env python3
"""Drive The Handy adapter on a frozen published server using only a loopback HTTP peer."""
import argparse
from contextlib import ExitStack
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
from threading import Lock, Thread
import time

SPEC = importlib.util.spec_from_file_location('soak', Path(__file__).with_name('run-portable-soak.py'))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
PREFIX = '/api/handy/v2'


def require(ok, why):
    if not ok:
        raise ValueError(why)


def run(frozen, dotnet, output):
    requests, motions = [], []
    lock = Lock()
    token, fixture_key = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    fail_motion = False

    class Peer(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def handle_request(self):
            nonlocal fail_motion
            code = 200
            path = self.path.removeprefix(PREFIX)
            if self.headers.get('Transfer-Encoding', '').lower() == 'chunked':
                chunks = bytearray()
                while True:
                    lead = self.rfile.readline(80)
                    size = int(lead.split(b';', 1)[0].strip(), 16)
                    if size == 0:
                        if self.rfile.readline(80) != b'\r\n':
                            raise ValueError('unexpected HTTP chunk trailer')
                        break
                    if size < 0 or len(chunks) + size > 16_384:
                        raise ValueError('oversized fixture command')
                    chunks.extend(self.rfile.read(size))
                    if self.rfile.read(2) != b'\r\n':
                        raise ValueError('invalid chunk framing')
                raw_body = bytes(chunks)
            else:
                length = int(self.headers.get('Content-Length', 0))
                if not 0 <= length <= 16_384:
                    raise ValueError('invalid fixture body length')
                raw_body = self.rfile.read(length)
            data = json.loads(raw_body) if raw_body else None
            with lock:
                if not self.path.startswith(PREFIX + '/') or self.headers.get('X-Connection-Key') != fixture_key:
                    code, payload = 401, {}
                elif self.command == 'PUT' and path == '/hdsp/xpt':
                    code, payload = (503, {}) if fail_motion else (200, {'result': 0})
                    fail_motion = False
                    motions.append({'body': data, 'status': code})
                elif self.command == 'PUT' and path == '/mode' and data == {'mode': 2}:
                    payload = {'result': 0}
                elif self.command == 'GET' and path in ('/connected', '/info', '/servertime'):
                    payload = {'/connected': {'connected': True}, '/info': {'fwStatus': 0}, '/servertime': {'serverTime': 123}}[path]
                else:
                    code, payload = 404, {}
                requests.append({'method': self.command, 'path': path, 'status': code})
            raw = json.dumps(payload).encode()
            self.send_response(code)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(raw)))
            self.end_headers()
            try:
                self.wfile.write(raw)
            except (BrokenPipeError, ConnectionResetError):
                pass

        do_GET = do_PUT = handle_request

    base = f'http://127.0.0.1:{soak.free_port()}'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-handy-http-')))
        peer = stack.enter_context(ThreadingHTTPServer(('127.0.0.1', 0), Peer))
        worker = Thread(target=peer.serve_forever, daemon=True)
        worker.start()
        stack.callback(peer.shutdown)
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_THE_HANDY_CONNECTION_KEY=fixture_key,
                   MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{name.upper()}_ROOT': str(root / name) for name in ('config', 'logs', 'scripts', 'keys')})
        with output.with_suffix('.server.log').open('wb') as sink:
            proc = subprocess.Popen([dotnet, frozen / 'MultiFunPlayer.Server.dll'], cwd=frozen, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method='GET', payload=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, payload)

        def target():
            result, = api('output-targets')
            return result

        def counts():
            with lock:
                return len(motions)

        def window(name, seconds=.6):
            begin = counts()
            time.sleep(seconds)
            with lock:
                data = list(motions[begin:])
            expected = {'position': 42, 'duration': 50, 'immediateResponse': True, 'stopOnTarget': True}
            require(len(data)>=9 and all(x=={'status':200,'body':expected} for x in data), f'{name} did not receive settled HDSP commands')
            return data

        try:
            soak.wait_for_live(base, 15)
            shape = {'id':'handy','name':'isolated Handy fixture','protocol':'the-handy','updateRateHz':20,
                     'endpoint':f'http://127.0.0.1:{peer.server_port}{PREFIX}/','sourceAxis':'L0'}
            require(api('output-targets','POST',shape)['connected'], 'published adapter did not handshake')
            api('media-sources','POST',{'id':'clock','name':'Internal','kind':'internal','endpoint':''})
            api('device-axes/L0','PUT',{'minimum':0,'maximum':1,'interpolation':'Linear','autoHomeEnabled':False})
            def fixture(value):
                return {'actions':[{'at':0,'pos':value},{'at':90000,'pos':value}]}
            api('scripts','POST',{'id':'handy.funscript','content':json.dumps(fixture(42))})
            api('scripts/load','POST',{'name':'guard.funscript','axis':'L0','content':fixture(5)})
            route={'sourceId':'clock','outputIds':['handy'],'scriptId':'handy.funscript','scriptMatchMode':'manual','loopEnabled':False}
            api('runtime/routes','PUT',{'routes':[route]}); soak.check_route(base,token,route)
            api('player/play','POST',{})
            time.sleep(4.5)
            first=window('initial')
            with lock:
                fail_motion=True
            end=time.monotonic()+4
            while target()['connected'] and time.monotonic()<end:
                time.sleep(.05)
            failed=target()
            require(not failed['connected'] and failed['lastError'], 'HTTP 503 did not surface as a disconnected target')
            stationary=counts(); time.sleep(.3)
            require(counts()==stationary,'movement requests continued during disconnected interval')
            require(api('output-targets/handy/connect','POST',{})['connected'], 'manual reconnect did not succeed')
            time.sleep(.15)
            after=window('reconnected')
            require(target()['reconnects']==1,'reconnect count did not advance')
            api('player/stop','POST',{})
            time.sleep(15)
            stopped=counts(); time.sleep(2)
            require(counts()==stopped and api('status')['state']=='Stopped','settled stop sent another HDSP movement')
            require(fixture_key not in (root/'config/output-targets.json').read_text()
                    and fixture_key not in json.dumps(target()), 'fixture key leaked in normal persistence or readback')
            with lock:
                phases = [x for x in requests if x['path'] != '/hdsp/xpt']
                failure = [x for x in motions if x['status'] != 200]
            four = [('GET','/connected'),('GET','/info'),('PUT','/mode'),('GET','/servertime')]
            require([(x['method'],x['path']) for x in phases]==four*2 and all(x['status']==200 for x in phases)
                    and [x['status'] for x in failure]==[503],'expected both handshake sequences and one HTTP fault')
            return {'handshakes':phases,'injectedFault':failure,'settledBefore':first,'settledAfter':after,
                    'stopSettledSeconds':15,'idleWindowSeconds':2,'reconnects':1,'keyAbsentFromConfigAndApi':True}
        finally:
            require(soak.stop_process(proc), 'test server did not stop gracefully')


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--frozen',type=Path,required=True)
    p.add_argument('--dotnet',default='dotnet')
    p.add_argument('--output',type=Path,required=True)
    args=p.parse_args()
    frozen=args.frozen.resolve(strict=True)
    args.output.parent.mkdir(parents=True,exist_ok=True)
    report={'result':'pass','scope':'published Linux Server and loopback HDSP HTTP software peer; no real vendor service or hardware',
            'assemblySha256':{f.name:soak.sha256_file(f) for f in frozen.glob('MultiFunPlayer.*.dll')}}
    try:
        report['lifecycle']=run(frozen,args.dotnet,args.output)
    except (ValueError, RuntimeError, OSError, KeyError) as error:
        report.update(result='fail',error=str(error))
    args.output.write_text(json.dumps(report,indent=2)+'\n')
    print(f"{report['result']}: {args.output}")
    return int(report['result']!='pass')


if __name__=='__main__':
    raise SystemExit(main())
