#!/usr/bin/env python3
"""Exercise real Linux HTTP media polling and TCP output with independent fixture clocks."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
from threading import Lock, Thread
import time
from urllib.parse import parse_qs, urlsplit
from urllib.request import urlopen


SPEC = importlib.util.spec_from_file_location("slow_tcp_route", Path(__file__).with_name("check-slow-tcp-route.py"))
probe = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(probe)
soak = probe.soak
TOLERANCE = 12  # One TCode unit ~= 20 ms of media time for these fixture slopes.


class MediaFixture:
    def __init__(self, id, initial, speed):
        self.id, self.initial, self.speed = id, initial, speed
        self.lock = Lock()
        self.anchors = [(time.monotonic(), initial)]
        self.polls = 0
        self.controls = []

    def position(self, now):
        with self.lock:
            at, initial = next((x for x in reversed(self.anchors) if x[0] <= now), self.anchors[0])
            return initial + max(0, now - at) * self.speed

    def expected(self, time_at_wire):
        position = self.position(time_at_wire)
        start, slope = (15, .5) if self.id == "a" else (75, -.5)
        return round(9999 * (start + slope * position) / 100)

    def seek(self, position):
        with self.lock:
            self.anchors.append((time.monotonic(), position))
            self.controls.append(position)

    def sessions(self):
        with self.lock:
            self.polls += 1
        return [
            {"Id": "wrong-session", "DeviceId": "not-the-selected-device",
             "PlayState": {"PositionTicks": 0, "IsPaused": True},
             "NowPlayingItem": {"Id": "wrong", "Path": "/wrong.mp4", "RunTimeTicks": 1_000_000_000}},
            {"Id": f"session-{self.id}", "DeviceId": f"device-{self.id}",
             "PlayState": {"PositionTicks": round(self.position(time.monotonic()) * 10**7),
                           "IsPaused": False, "PlaybackRate": self.speed},
             "NowPlayingItem": {"Id": self.id, "Path": f"/{self.id}.mp4", "RunTimeTicks": 1_000_000_000}},
        ]

    def handler(self, token, token_header="X-MediaBrowser-Token"):
        fixture = self

        class Http(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def reply(self, code, payload):
                body = json.dumps(payload).encode()
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                try:
                    self.wfile.write(body)
                except (BrokenPipeError, ConnectionResetError):
                    pass

            def do_GET(self):
                if self.headers.get(token_header) != token:
                    self.reply(401, {})
                elif urlsplit(self.path).path == "/Sessions":
                    self.reply(200, fixture.sessions())
                elif urlsplit(self.path).path == "/System/Ping":
                    self.reply(200, "Fixture")
                else:
                    self.reply(404, {})

            def do_POST(self):
                url = urlsplit(self.path)
                if self.headers.get(token_header) != token:
                    self.reply(401, {})
                elif url.path != f"/Sessions/session-{fixture.id}/Playing/Seek":
                    self.reply(404, {})
                else:
                    try:
                        position = int(parse_qs(url.query)["SeekPositionTicks"][0]) / 10**7
                    except (ValueError, KeyError, IndexError):
                        self.reply(400, {})
                        return
                    fixture.seek(position)
                    self.reply(200, {})

        return Http


def verify_wire(records, oracle, start, end, rate=100):
    measured = [(stamp, value) for stamp, value in records if start <= stamp < end]
    error = max((abs(value - oracle(stamp)) for stamp, value in measured), default=None)
    hz = (len(measured) - 1) / (measured[-1][0] - measured[0][0]) if len(measured) > 1 and measured[-1][0] > measured[0][0] else None
    return {"frames": len(measured), "observedHz": hz, "maxTCodeError": error,
            "passed": hz is not None and rate * .98 <= hz <= rate * 1.02 and error is not None and error <= TOLERANCE
            and len(measured) >= (end-start)*rate*.98}


def run(args, report):
    server = args.server.resolve(strict=True)
    report["harnessSha256"] = {file.name: soak.sha256_file(file) for file in
                               (Path(__file__), Path(probe.__file__), Path(soak.__file__))}
    report["assemblySha256"] = {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    token = secrets.token_urlsafe(24)
    media_token = secrets.token_urlsafe(24)
    base = f"http://127.0.0.1:{soak.free_port()}"
    origin = time.monotonic()
    media = {"a": MediaFixture("a", 3, 1.25), "b": MediaFixture("b", 18, .5)}
    if args.only_source:
        media = {args.only_source: media[args.only_source]}
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-media-isolation-")))
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "keys", "scripts", "logs")})
        offset_file = root / 'wall-offset.txt'
        if args.wall_clock_library:
            library = args.wall_clock_library.resolve(strict=True)
            if any(ch.isspace() or ch == ':' for ch in str(library)):
                raise ValueError('wall clock fixture path must be one LD_PRELOAD file')
            offset_file.write_text('0\n', encoding='ascii')
            env.update(LD_PRELOAD=str(library), MFP_TEST_WALL_OFFSET_FILE=str(offset_file))
            report['wallClockLibrarySha256'] = soak.sha256_file(library)
            report['wallClockJumps'] = []
        http = {}
        for key, fixture in media.items():
            mock = stack.enter_context(ThreadingHTTPServer(("127.0.0.1", 0), fixture.handler(media_token)))
            thread = Thread(target=mock.serve_forever, daemon=True)
            thread.start()
            stack.callback(thread.join, 2)
            stack.callback(mock.shutdown)
            http[key] = f"http://127.0.0.1:{mock.server_port}"
        listeners = {}
        for target in ("a-main", "a-copy", "b-main"):
            if target[0] not in media or (args.only_source and target.endswith("-copy")):
                continue
            sock = stack.enter_context(socket.socket())
            sock.bind(("127.0.0.1", 0))
            sock.listen(1)
            sock.settimeout(5)
            listeners[target] = sock
        with args.output.with_suffix(".server.log").open("wb") as log:
            proc = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method="GET", body=None):
            return soak.request_json(base, f"/api/v1/{path}", token, method, body)

        def check_route(expected):
            actual = api("runtime/routes")
            if sorted(actual, key=lambda x: x["sourceId"]) != expected:
                raise RuntimeError(f"route readback mismatch: {actual!r}")
            return actual

        try:
            soak.wait_for_live(base, 20)
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            for target, sock in listeners.items():
                if not api("output-targets", "POST", {"id": target, "name": target, "protocol": "tcp",
                           "endpoint": f"127.0.0.1:{sock.getsockname()[1]}", "updateRateHz": args.target_rate})["connected"]:
                    raise RuntimeError(f"target {target} failed to connect")
            routes = []
            for key, points in (("a", (15, 65)), ("b", (75, 25))):
                if key not in media:
                    continue
                source = api("media-sources", "POST", {"id": key, "name": key, "kind": "jellyfin", "endpoint": http[key],
                             "deviceId": f"device-{key}", "secretValue": media_token})
                if not source["connected"] or source["mediaState"]["playbackSpeed"] != media[key].speed:
                    raise RuntimeError(f"source {key} did not connect with its own playback clock")
                script = f"clock-{key}.funscript"
                content = json.dumps({"actions": [{"at": 0, "pos": points[0]}, {"at": 100000, "pos": points[1]}]})
                if api("scripts", "POST", {"id": script, "content": content})["id"] != script:
                    raise RuntimeError("fixture script did not upload")
                routes.append({"sourceId": key, "outputIds": [name for name in sorted(listeners) if name.startswith(f"{key}-")],
                               "scriptId": script, "scriptMatchMode": "manual", "loopEnabled": False})
            api("runtime/routes", "PUT", {"routes": routes})
            report["initialRoutes"] = check_route(routes)
            wires = {name: probe.Wire(stack.enter_context(listener.accept()[0])) for name, listener in listeners.items()}
            stages = []

            def drain(seconds):
                now = time.monotonic()
                probe.drain(now + seconds, *wires.values())
                return now, now + seconds

            drain(6)  # initial state and default smooth sync settle
            stages.append(("before-seeks", *drain(3), set()))
            with ThreadPoolExecutor(max_workers=1) as worker:
                if args.wall_clock_library:
                    def witness(expected):
                        deadline = time.monotonic() + 2.3
                        while time.monotonic() < deadline:
                            before = time.time()
                            with urlopen(base + '/health/live', timeout=.8) as response:
                                server_wall = parsedate_to_datetime(response.headers['Date']).timestamp()
                            after = time.time()
                            displacement = server_wall - (before + after) / 2
                            if abs(displacement - expected) <= 2:
                                return {'serverUnixSeconds': server_wall, 'realTimeBracket': [before, after],
                                        'displacementSeconds': displacement, 'observedAtSeconds': time.monotonic() - origin}
                            time.sleep(.05)
                        raise RuntimeError(f'HTTP Date never corroborated process wall-clock offset {expected}')

                    def jump(delta):
                        time.sleep(.35)  # Preserve receiver records immediately before the step.
                        a = time.monotonic()
                        replacement = offset_file.with_suffix('.new')
                        replacement.write_text(f'{delta}\n', encoding='ascii')
                        os.replace(replacement, offset_file)
                        b = time.monotonic()
                        result = {'clockOffsetSeconds': delta, 'writeBracketSinceOrigin': [a-origin, b-origin]}
                        report['wallClockJumps'].append(result)
                        result['witness'] = witness(delta)
                        return a, b

                    report['wallClockInitial'] = witness(0)
                    for index, value in enumerate((3600, -3600, 0), 1):
                        changed = worker.submit(jump, value)
                        started, ended = drain(3)
                        a, b = changed.result(4)
                        if not started < a <= b < ended - .75 or b-a > .04:
                            raise RuntimeError('wall jump did not occur inside the continuous capture window')
                        stages.append((f'wall-jump-{index}', started, ended, set()))
                        stages.append((f'wall-crossing-{index}', a-.25, b+.75, set()))
                for key, position in (("a", 45), ("b", 55)):
                    if key not in media:
                        continue
                    issued = time.monotonic()
                    pending = worker.submit(api, f"media-sources/{key}/seek", "POST", {"positionSeconds": position})
                    _, settle_end = drain(5)
                    status = pending.result(5)
                    if status["id"] != key or not status["connected"]:
                        raise RuntimeError(f"remote seek acknowledgement wrong for {key}")
                    # The other clock remains valid throughout the entire seek and
                    # smooth-sync interval, not only after it has ended.
                    if len(media) > 1:
                        stages.append((f"during-{key}-seek-unaffected-targets", issued, settle_end, {key}))
                    stages.append((f"after-{key}-seek", *drain(3), set()))
            report["finalRoutes"] = check_route(routes)
            report["sources"] = {key: {"speed": f.speed, "polls": f.polls, "seekPositions": list(f.controls),
                                       "anchors": [[t-origin, pos] for t, pos in f.anchors]} for key, f in media.items()}
            if any(media[key].controls != [45 if key == "a" else 55] for key in media):
                raise RuntimeError("upstream seek leaked to the wrong session or was duplicated")
            wire_path = args.output.with_suffix(".wire.jsonl")
            with wire_path.open("w", encoding="utf-8") as capture:
                for target, wire in wires.items():
                    lines = wire.raw.split(b"\n")[:-1] if args.wall_clock_library else [None] * len(wire.records)
                    for (stamp, value), payload in zip(wire.records, lines, strict=True):
                        row = {"target": target, "elapsedSeconds": stamp-origin, "l0": value}
                        if payload is not None:
                            row['line'] = payload.decode('ascii')
                        capture.write(json.dumps(row) + "\n")
            report["wireSha256"] = soak.sha256_file(wire_path)
            report["windows"] = {}
            report["measurementWindows"] = {name: {"from": start-origin, "until": end-origin} for name, start, end, _ in stages}
            for name, start, end, excluded in stages:
                rows = {target: verify_wire(wire.records, media[target[0]].expected, start, end, args.target_rate)
                        for target, wire in wires.items() if target[0] not in excluded}
                if name.startswith('wall-'):
                    for target, measurement in rows.items():
                        times = [stamp for stamp, _ in wires[target].records if start <= stamp < end]
                        measurement['maxReceiveGapMs'] = max(((b-a)*1000 for a,b in zip(times,times[1:])), default=None)
                        measurement['passed'] &= measurement['maxReceiveGapMs'] is not None and measurement['maxReceiveGapMs'] <= 100
                report["windows"][name] = rows
                if not all(row["passed"] for row in rows.values()):
                    report["failures"].append(f"TCP disagreed with the independent oracle in {name}")
            final = api("output-targets")
            report["targetCounters"] = {target["id"]: {field: target[field] for field in
                                        ("failedFrames", "coalescedFrames", "supersededFrames", "reconnects")} for target in final}
            if (any(not target["connected"] or target["updateRateHz"] != args.target_rate for target in final)
                    or any(entry[key] for entry in report["targetCounters"].values()
                           for key in ("failedFrames", "supersededFrames", "reconnects"))
                    or any((entry["coalescedFrames"] > 0) != (args.target_rate < 100)
                           for entry in report["targetCounters"].values())):
                report["failures"].append("unexpected output target counter or disconnect")
        finally:
            report["gracefulShutdown"] = soak.stop_process(proc)
            if not report["gracefulShutdown"]:
                report["failures"].append("server did not stop gracefully")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--only-source", choices=("a", "b"), help="run an isolated single-source/single-target reference")
    parser.add_argument("--target-rate", type=int, choices=(20, 50, 100), default=100)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument('--wall-clock-library', type=Path, help='preload only the isolated candidate process for D03 realtime jump tests')
    args = parser.parse_args()
    if args.wall_clock_library and (args.only_source or args.target_rate != 100):
        parser.error('wall clock jump fixture requires the mixed two-source 100 Hz case')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "linux-real-http-jellyfin-fixtures-independent-routes-real-tcp",
              "startedAtUtc": datetime.now(timezone.utc).isoformat(), "wireToleranceTCodeUnits": TOLERANCE,
              "engineHz": 100, "targetRateHz": args.target_rate, "onlySource": args.only_source, "failures": []}
    try:
        run(args, report)
    except Exception as error:
        report["failures"].append(f"{type(error).__name__}: {error}")
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    report["result"] = "fail" if report["failures"] else "pass"
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
