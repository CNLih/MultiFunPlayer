#!/usr/bin/env python3
"""Exercise desktop script-axis assembly expectations against a Linux routed TCP wire."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import tempfile
import time


SPEC = importlib.util.spec_from_file_location("slow_tcp_route", Path(__file__).with_name("check-slow-tcp-route.py"))
wire_tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(wire_tool)
soak = wire_tool.soak
FIELD = re.compile(rb"([A-Z][0-9])([0-9]{4})(?:I[0-9]+)?")


class AxisWire(wire_tool.Wire):
    def __init__(self, sock):
        super().__init__(sock)
        self.lines = []

    def read(self):
        chunk = self.sock.recv(8192)
        if not chunk:
            raise ConnectionError("the routed TCP peer closed")
        *lines, self.tail = (self.tail + chunk).split(b"\n")
        if len(self.tail) > 4096:
            raise ValueError("oversized unterminated TCP line")
        for line in lines:
            fields = [FIELD.fullmatch(field) for field in line.split()]
            if not fields or any(field is None for field in fields):
                raise ValueError(f"unexpected TCP line: {line!r}")
            values = {field[1].decode(): int(field[2]) for field in fields}
            if len(values) != len(fields):
                raise ValueError("duplicated TCP axis")
            self.records.append(values)
            self.lines.append(line.decode('ascii'))


def matches(actual, expected):
    return set(actual) == set(expected) and all(abs(actual[axis] - round(value*9999/100)) <= 1
                                                for axis, value in expected.items())


def actions(value):
    return [{"at": 0, "pos": value}, {"at": 120000, "pos": value}]


def run(args, report):
    server = args.server.resolve(strict=True)
    report["assemblySha256"] = {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    report["harnessSha256"] = {path.name: soak.sha256_file(path) for path in
                               map(Path, (__file__, wire_tool.__file__, soak.__file__))}
    token = secrets.token_urlsafe(24)
    base = f"http://127.0.0.1:{soak.free_port()}"
    with tempfile.TemporaryDirectory(prefix="mfp-script-axes-") as temp, socket.socket() as listener, \
            args.output.with_suffix('.wire.jsonl').open('w', encoding='utf-8') as trace:
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{n.upper()}_ROOT": str(Path(temp) / n) for n in ("config", "keys", "scripts", "logs")})
        if args.fnos_profile:
            env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)
        with args.output.with_suffix(".server.log").open("wb") as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method="GET", payload=None):
            return soak.request_json(base, f"/api/v1/{path}", token, method, payload)

        try:
            soak.wait_for_live(base, 15)
            if args.fnos_profile and not api('settings')['fnosScriptAccess']['available']:
                raise RuntimeError('fnOS profile was requested but not recognized')
            target = api("output-targets", "POST", {"id": "axes-wire", "name": "Axis probe", "protocol": "tcp",
                         "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "updateRateHz": 100})
            source = api("media-sources", "POST", {"id": "internal", "name": "Isolated Internal", "kind": "internal", "endpoint": ""})
            if not target["connected"] or not source["connected"]:
                raise RuntimeError("clock or target did not connect")
            for axis in ("L0", "R1", "R2", "L1", "L2"):
                api(f"device-axes/{axis}", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})

            fixtures = {
                "multi.funscript": {"actions": actions(20), "axes": [{"id": "R2", "actions": actions(70)}]},
                "split.funscript": {"actions": actions(30)}, "split.roll.funscript": {"actions": actions(65)},
                "conflict.funscript": {"actions": actions(35), "axes": [{"id": "R2", "actions": actions(73)}]},
                "conflict.pitch.funscript": {"actions": actions(43)}, "conflict.roll.funscript": {"actions": actions(61)},
                "next.funscript": {"actions": actions(42)},
            }
            for script, content in fixtures.items():
                if api("scripts", "POST", {"id": script, "content": json.dumps(content)})["id"] != script:
                    raise RuntimeError(f"unexpected saved script ID: {script}")
            report["syntheticScripts"] = fixtures
            api("scripts/load", "POST", {"name": "axes-clock-guard.funscript", "axis": "L0", "content": {"actions": actions(5)}})
            with listener.accept()[0] as connection:
                wire = AxisWire(connection)
                api("player/play", "POST", {})

                def drain(seconds):
                    wire_tool.drain(time.monotonic() + seconds, wire)

                def route(script, reset=False):
                    if reset:
                        api("runtime/routes", "PUT", {"routes": []})
                        drain(.15)
                    expected = {"sourceId": source["id"], "outputIds": [target["id"]], "scriptId": script,
                                "scriptMatchMode": "manual", "loopEnabled": False}
                    api("runtime/routes", "PUT", {"routes": [expected]})
                    soak.check_route(base, token, expected)

                def sample(name, expected, settle=.25):
                    drain(settle)
                    offset = len(wire.records)
                    drain(.22)
                    frames = wire.records[offset:]
                    if len(frames) < 10:
                        raise RuntimeError(f"{name}: insufficient TCP samples")
                    bad = [row for row in frames if not matches(row, expected)]
                    for line in wire.lines[offset:]:
                        trace.write(json.dumps({'case': name, 'line': line}) + '\n')
                    report["cases"][name] = {"expectedPercent": expected, "frames": len(frames), "mismatches": len(bad),
                                              "wireExamples": frames[:3], "result": "fail" if bad else "pass"}

                route("multi.funscript", reset=True)
                sample("standalone-multi-axis", {"L0": 20, "R2": 70})
                route("next.funscript")  # leave same route session active across the change
                sample("switch-clears-old-axis", {"L0": 42}, settle=4.5)
                route("split.funscript", reset=True)
                sample("separate-axis-sidecar", {"L0": 30, "R1": 65})
                api("scripts", "POST", {"id": "split.roll.funscript", "content": json.dumps({"actions": actions(82)}), "overwrite": True})
                if json.loads(api("scripts/split.roll.funscript")["content"])["actions"] != actions(82):
                    raise RuntimeError("sidecar overwrite failed, cannot test dependency invalidation")
                sample("replaced-sidecar-invalidates-active-base", {"L0": 30, "R1": 82}, settle=4.5)
                route("conflict.funscript", reset=True)
                sample("multi-axis-file-precedes-sidecars", {"L0": 35, "R2": 73})
                api("device-axes/R2", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear", "linkAxis": "L0"})
                route("next.funscript", reset=True)
                sample("link-fills-empty-track", {"L0": 42, "R2": 42})
                route("multi.funscript", reset=True)
                sample("local-track-precedes-nonpriority-link", {"L0": 20, "R2": 70})
                priority = api("device-axes/R2", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear",
                               "linkAxis": "L0", "linkHasPriority": True})
                route("multi.funscript", reset=True)
                sample("priority-link-overrides-local-track", {"L0": 20, "R2": 20})
                report["cases"]["priority-link-overrides-local-track"]["priorityApiReadback"] = priority.get("linkHasPriority")
                if priority.get("linkHasPriority") is not True:
                    report["cases"]["priority-link-overrides-local-track"]["result"] = "fail"

                if args.verify_detach:
                    api("device-axes/R2", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear",
                        "linkAxis": "", "autoHomeEnabled": True, "autoHomeInsideScript": False,
                        "autoHomeDelay": .05, "autoHomeDuration": .1, "autoHomeTarget": .25})
                    route("conflict.funscript", reset=True)
                    sample("detach-baseline", {"L0": 35, "R2": 73}, settle=4.6)
                    detached = {"sourceId": source["id"], "outputIds": [target["id"]],
                                "scriptId": "conflict.funscript", "scriptMatchMode": "manual", "loopEnabled": False,
                                "detachedScriptAxes": ["R2"], "syncOnScriptResourceChanged": False}
                    api("runtime/routes", "PUT", {"routes": [detached]})
                    soak.check_route(base, token, detached)
                    sample("explicit-detach-auto-homes", {"L0": 35, "R2": 25})
                    # Switch binding without recreating the route; previous detached axis must disappear.
                    route("next.funscript")
                    sample("new-resource-clears-detached-history", {"L0": 42}, settle=4.6)

                api("device-axes/L1", "PUT", {"minimum": 0, "maximum": 1, "linkAxis": "L2"})
                try:
                    response = api("device-axes/L2", "PUT", {"minimum": 0, "maximum": 1, "linkAxis": "L1"})
                except RuntimeError as error:
                    if not re.search(r"HTTP (?:400|409|422):", str(error)):
                        raise
                    response = None
                persisted = {row["axis"]: row.get("linkAxis") for row in api("device-axes") if row["axis"] in ("L1", "L2")}
                report["cases"]["reject-axis-link-cycle"] = {"result": "pass" if response is None and persisted == {"L1": "L2", "L2": None} else "fail",
                                                              "rejected": response is None, "readback": persisted}
                report["wireSamples"] = len(wire.records)
        finally:
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                raise RuntimeError("server shutdown was not graceful")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--verify-detach", action="store_true")
    parser.add_argument("--fnos-profile", action="store_true", help="exercise same-host fnOS profile only")
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "linux-routed-TCP-vs-desktop-repository-axis-expectations",
              "startedAtUtc": datetime.now(timezone.utc).isoformat(), "cases": {}, "fnosProfile": args.fnos_profile}
    try:
        run(args, report)
        report["result"] = "pass" if len(report["cases"]) == (12 if args.verify_detach else 9) and all(c["result"] == "pass" for c in report["cases"].values()) else "fail"
    except (OSError, ValueError, RuntimeError, KeyError) as error:
        report.update(result="error", error=str(error))
    trace_path = args.output.with_suffix('.wire.jsonl')
    if trace_path.is_file():
        report["wireSha256"] = soak.sha256_file(trace_path)
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
