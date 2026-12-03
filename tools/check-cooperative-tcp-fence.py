#!/usr/bin/env python3
"""Rehearse a receiver-cooperative TCP epoch fence against the frozen Linux service.

This models a receiver's execute admission, not an actuator. It intentionally
requires an out-of-band receiver fence acknowledgement and a replacement TCP
connection. Neither legacy TCode nor stock receivers provide this guarantee.
"""
import argparse
from contextlib import ExitStack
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

SPEC = importlib.util.spec_from_file_location('slow', Path(__file__).with_name('check-slow-tcp-route.py'))
slow = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(slow)
soak = slow.soak


class ReceiverFence:
    """A serialized admission gate; one generation per accepted connection."""
    def __init__(self):
        self.generation = 1
        self.armed = True
        self.current_receipt = None
        self.discarded = 0
        self.executed = []  # Test log only; there is no hardware output.
        self.trace = []

    def record(self, event, **fields):
        self.trace.append({'type': event, 'monotonicNs': time.monotonic_ns(), **fields})

    def fence(self, generation):
        if not self.armed or generation != self.generation:
            raise ValueError('cannot fence a stale or inactive generation')
        self.armed = False
        self.current_receipt = object()
        self.record('fence-ack', generation=generation)
        return self.current_receipt

    def activate(self, replacement, receipt):
        if self.armed or replacement != self.generation + 1 or receipt is not self.current_receipt:
            raise ValueError('cannot activate without the current fence acknowledgement and next generation')
        self.generation = replacement
        self.current_receipt = None
        self.armed = True
        self.record('activate', generation=replacement)

    def offer(self, generation, values, origin='test'):
        admitted = self.armed and generation == self.generation
        self.record('offer', generation=generation, values=values, origin=origin, admitted=admitted)
        if not admitted:
            self.discarded += len(values)
        else:
            self.executed.extend((generation, value) for value in values)


def receive_prefix(sock, size):
    """Read precisely the prefix measured before seek, never future bytes."""
    prefix = bytearray()
    while len(prefix) < size:
        chunk = sock.recv(size - len(prefix))
        if not chunk:
            break
        prefix.extend(chunk)
    return bytes(prefix)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def run(server, dotnet, duration, output, report):
    base = f'http://127.0.0.1:{soak.free_port()}'
    token = secrets.token_urlsafe(24)
    mode = 'seek' if duration == 1 else 'pause-seek-resume'
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='mfp-cooperative-fence-')))
        env = {k: v for k, v in os.environ.items() if not k.startswith(('MFP_', 'TRIM_', 'ASPNETCORE_'))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ='100', MFP_PLAYBACK_PROFILE='portable')
        env.update({f'MFP_{k.upper()}_ROOT': str(root / k) for k in ('scripts', 'config', 'keys', 'logs')})
        listeners = {}
        for id in ('fenced', 'healthy'):
            s = listeners[id] = stack.enter_context(socket.socket())
            if id == 'fenced':
                s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024)
            s.bind(('127.0.0.1', 0))
            s.listen(2)
            s.settimeout(5)
        log_path = output.with_suffix(f'.{duration}s.server.log')
        with log_path.open('wb') as log:
            process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method='GET', payload=None):
            return soak.request_json(base, f'/api/v1/{path}', token, method, payload)

        def target_states():
            return {v['id']: {k: v[k] for k in ('connected', 'reconnects', 'failedFrames', 'sentFrames')}
                    for v in api('output-targets')}

        def route_state():
            return sorted(api('runtime/routes'), key=lambda r: r['sourceId'])

        try:
            soak.wait_for_live(base, 20)
            api('device-axes/L0', 'PUT', {'minimum': 0, 'maximum': 1, 'interpolation': 'Linear', 'autoHomeEnabled': False})
            routes = []
            for id, plateau in (('fenced', (20, 80)), ('healthy', (30, 90))):
                require(api('output-targets', 'POST', {'id': id, 'name': id, 'protocol': 'tcp', 'updateRateHz': 100,
                    'endpoint': f'127.0.0.1:{listeners[id].getsockname()[1]}', 'tcodeOutputPrecision': 4})['connected'], f'{id} output not connected')
                require(api('media-sources', 'POST', {'id': id, 'name': id, 'kind': 'internal',
                    'endpoint': ''})['connected'], f'{id} source not connected')
                script = f'{id}.funscript'
                api('scripts', 'POST', {'id': script, 'content': json.dumps(slow.plateau(*plateau))})
                routes.append({'sourceId': id, 'outputIds': [id], 'scriptId': script, 'scriptMatchMode': 'manual', 'loopEnabled': False})
            api('runtime/routes', 'PUT', {'routes': routes})
            require(route_state() == routes, 'initial route readback differs from fixture')
            api('scripts/load', 'POST', {'name': 'guard.funscript', 'axis': 'L0', 'content': slow.plateau(5, 5)})
            old, healthy = (slow.Wire(stack.enter_context(listeners[id].accept()[0])) for id in ('fenced', 'healthy'))
            require(api('player/play', 'POST', {})['state'] == 'Playing', 'play not acknowledged')
            slow.drain(time.monotonic() + 5.5, old, healthy)
            require(len(old.records) >= 100 and 1998 <= old.records[-1][1] <= 2001
                    and 2998 <= healthy.records[-1][1] <= 3001, 'old plateaus not observed')
            gate = ReceiverFence()
            already_parsed = [v for _, v in old.records[-12:]]  # Simulated local dispatch backlog.
            gate.offer(1, [old.records[-13][1]], 'positive-control')  # Positive control before fence.
            before = target_states()
            t0 = time.monotonic()
            slow.drain(t0 + duration / 2, healthy)
            kernel_count = slow.queued_bytes(old.sock)
            require(kernel_count > 0, 'no old kernel receive bytes before the fence')
            receipt = gate.fence(1)  # Out-of-band receiver Ack, not a TCode command.
            fence_at = time.monotonic()
            gate.offer(1, already_parsed, 'old-preparsed')
            require(not api('output-targets/fenced/disconnect', 'POST', {})['connected'], 'old sender disconnected state not confirmed')
            gate.record('sender-disconnected', generation=1)
            if mode == 'pause-seek-resume':
                require(api('player/pause', 'POST', {})['state'] == 'Paused', 'pause not acknowledged')
                gate.record('pause-ack')
            seek = api('player/seek', 'POST', {'positionSeconds': 30})
            require(seek['positionSeconds'] >= 30, 'seek not acknowledged')
            gate.record('seek-ack', positionSeconds=seek['positionSeconds'])
            if mode == 'pause-seek-resume':
                require(api('player/play', 'POST', {})['state'] == 'Playing', 'resume not acknowledged')
                gate.record('resume-ack')
            slow.drain(t0 + duration, healthy)
            old.sock.settimeout(2)
            raw = receive_prefix(old.sock, kernel_count)
            require(len(raw) == kernel_count, 'old pre-fence prefix not fully recovered after closing sender')
            # Drop prefix fragments so complete lines have indisputable origin.
            lines = raw.split(b'\n')[:-1]
            if old.tail and lines:
                lines = lines[1:]
            complete = [int(m[1]) for line in lines for fld in line.split() if (m := slow.L0.fullmatch(fld))]
            require(len(complete) == len(lines) and complete and all(1998 <= v <= 2001 for v in complete),
                    'old TCP prefix did not prove stale plateau bytes after sender disconnect')
            gate.offer(1, complete, 'old-tcp-prefix')
            old.sock.close()
            require(api('output-targets/fenced/connect', 'POST', {})['connected'], 'replacement sender did not connect')
            new = slow.Wire(stack.enter_context(listeners['fenced'].accept()[0]))
            gate.record('replacement-connected', generation=2)
            gate.activate(2, receipt)
            activate_at = time.monotonic()
            gate.offer(1, [already_parsed[0]], 'old-late-callback')  # Late old callback after activation.
            cutoff = len(healthy.records)
            slow.drain(activate_at + 5.5, new, healthy)
            gate.offer(2, [v for _, v in new.records], 'replacement-tcp')
            observed = gate.executed[1:]
            require(len(observed) >= 500 and all(epoch == 2 for epoch, _ in observed), 'invalid old-generation execution or missing replacement commands')
            require(7998 <= observed[-1][1] <= 8001 and 8998 <= healthy.records[-1][1] <= 9001,
                    'replacement and healthy routes did not reach separate seek destinations')
            require(gate.discarded == len(already_parsed) + len(complete) + 1, 'old generations not fully discarded')
            after = target_states()
            require(after['fenced']['reconnects'] == before['fenced']['reconnects'] + 1
                    and after['healthy']['reconnects'] == before['healthy']['reconnects']
                    and all(x['failedFrames'] == 0 for x in after.values()) and route_state() == routes,
                    'connection isolation or route readback failed')
            healthy_stall = sum(t0 <= stamp < activate_at for stamp, _ in healthy.records)
            healthy_after = len(healthy.records) - cutoff
            if mode == 'seek':
                require(healthy_stall >= 90, 'healthy route stopped during independent fencing')
            # Pause is an intentional shared Internal clock stop, unlike a fault.
            require(healthy_after >= 500, 'healthy route did not continue after activation/resume')
            trace_path = output.with_suffix(f'.{duration}s.gate.jsonl')
            prefix_path = output.with_suffix(f'.{duration}s.old-tcp.bin')
            trace_path.write_text(''.join(json.dumps(event) + '\n' for event in gate.trace), encoding='utf-8')
            prefix_path.write_bytes(raw)
            report.update(operation=mode, traceSha256=soak.sha256_file(trace_path),
                oldPrefixSha256=soak.sha256_file(prefix_path), oldPrefixStartsPartial=bool(old.tail), before=before, after=after, routeReadbacksMatch=True,
                oldKernelBytesAfterSenderDisconnect=len(raw), oldTCPCompleteLinesDiscarded=len(complete),
                oldAlreadyParsedDiscarded=len(already_parsed), lateOldCallbackDiscarded=1,
                oldEpochAcceptedAfterFence=0, newEpochAccepted=len(observed), newEpochFirstL0=observed[0][1],
                newEpochFinalL0=observed[-1][1], healthyReceivedUntilFenceActivation=healthy_stall,
                healthyReceivedAfterActivation=healthy_after, fenceToActivationMs=(activate_at - fence_at) * 1000)
        finally:
            report['gracefulShutdown'] = soak.stop_process(process)
            require(report['gracefulShutdown'], 'test process did not stop cleanly')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    server = args.server.resolve(strict=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {'startedAtUtc': datetime.now(timezone.utc).isoformat(), 'result': 'pass', 'cases': [],
              'scope': 'receiver-cooperative test gate over real Linux TCP; unique socket per epoch; not product behavior',
              'stockTcpA07': 'unchanged; old delivered commands still readable, no compatible production receiver tested',
              'assemblySha256': {p.name: soak.sha256_file(p) for p in server.parent.glob('MultiFunPlayer.*.dll')},
              'harnessSha256': {Path(p).name: soak.sha256_file(Path(p)) for p in (__file__, slow.__file__, soak.__file__)}}
    for duration in (1, 5):
        case = {'stallSeconds': duration, 'result': 'pass'}
        report['cases'].append(case)
        try:
            run(server, args.dotnet, duration, args.output, case)
        except (KeyError, ValueError, OSError, RuntimeError) as error:
            case.update(result='fail', error=str(error))
            report['result'] = 'fail'
    report['endedAtUtc'] = datetime.now(timezone.utc).isoformat()
    args.output.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(f"{report['result']}: {args.output}")
    return int(report['result'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
