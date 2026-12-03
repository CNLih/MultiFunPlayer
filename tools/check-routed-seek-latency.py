#!/usr/bin/env python3
"""Measure a conservative HTTP request-start -> directed TCode seek onset bound."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import importlib.util
import json
import math
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time


SPEC = importlib.util.spec_from_file_location("slow_tcp_route", Path(__file__).with_name("check-slow-tcp-route.py"))
wire_tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(wire_tool)
soak = wire_tool.soak
RATE = 100
LIMIT_MS = 2 * 1000 / RATE + 20
DWELL_SECONDS = 4.5


def nearest_rank(values, fraction):
    return sorted(values)[math.ceil(len(values) * fraction) - 1] if values else None


def detect_onset(records, start, end, before, after):
    direction = 1 if after > before else -1
    # Allow one integer of ambiguity at the initial plateau; require a
    # detectably changed command in the correct direction, not any heartbeat.
    return next(((clock, value) for clock, value in records
                 if start <= clock < end and direction * (value - before) >= 2), None)


def run(args, report):
    server = args.server.resolve(strict=True)
    token = secrets.token_urlsafe(24)
    url = f"http://127.0.0.1:{soak.free_port()}"
    report["assemblySha256"] = {asm.name: soak.sha256_file(asm) for asm in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    report["harnessSha256"] = {path.name: soak.sha256_file(path) for path in
                               (Path(__file__), Path(wire_tool.__file__), Path(soak.__file__))}
    with tempfile.TemporaryDirectory(prefix="mfp-seek-latency-") as temp, socket.socket() as listener:
        env = {key: val for key, val in os.environ.items() if not key.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=url, MFP_AUTH_TOKEN=token, MFP_TICK_HZ=str(RATE), MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(Path(temp) / name) for name in ("config", "keys", "scripts", "logs")})
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)
        with args.output.with_suffix(".server.log").open("wb") as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def api(path, method="GET", body=None):
            return soak.request_json(url, f"/api/v1/{path}", token, method, body)

        def seek(position):
            start = time.monotonic()
            status = api("player/seek", "POST", {"positionSeconds": position})
            return start, time.monotonic(), status

        try:
            soak.wait_for_live(url, 20)
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            target = api("output-targets", "POST", {"id": "latency-tcp", "name": "Loopback seek latency", "protocol": "tcp",
                         "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "enabled": True, "autoConnect": True,
                         "updateRateHz": RATE})
            source = api("media-sources", "POST", {"id": "latency-internal", "name": "Isolated Internal", "kind": "internal",
                         "endpoint": "", "enabled": True, "autoConnect": True})
            if not target["connected"] or not source["connected"] or source["kind"] != "internal":
                raise RuntimeError("test route endpoints did not connect")
            fixture = wire_tool.plateau(20, 80)
            text = json.dumps(fixture, separators=(",", ":"))
            script = "seek-latency.funscript"
            if api("scripts", "POST", {"id": script, "content": text})["id"] != script:
                raise RuntimeError("unexpected uploaded script ID")
            route = {"sourceId": source["id"], "outputIds": [target["id"]], "scriptId": script,
                     "scriptMatchMode": "manual", "loopEnabled": False}
            api("runtime/routes", "PUT", {"routes": [route]})
            report["startupRouteReadback"] = soak.check_route(url, token, route)
            guard = "seek-latency-guard.funscript"
            api("scripts/load", "POST", {"name": guard, "axis": "L0", "content": wire_tool.plateau(5, 5)})
            api("player/play", "POST", {})
            with listener.accept()[0] as conn, ThreadPoolExecutor(max_workers=1) as executor:
                wire = wire_tool.Wire(conn)
                wire_tool.drain(time.monotonic() + 6, wire)
                for index in range(args.samples):
                    old, new, position = (2000, 7999, 30) if not index % 2 else (7999, 2000, 5)
                    before = wire.records[-20:]
                    if len(before) < 20 or any(abs(value - old) > 1 for _, value in before):
                        raise RuntimeError(f"seek {index}: preceding TCP plateau not demonstrated")
                    offset = len(wire.records)
                    future = executor.submit(seek, position)
                    stop = time.monotonic() + DWELL_SECONDS
                    wire_tool.drain(stop, wire)
                    sent, acknowledged, status = future.result(5)
                    after = wire.records[offset:]
                    onset = detect_onset(after, sent, stop, old, new)
                    tail = after[-20:]
                    reached = len(tail) == 20 and all(abs(value - new) <= 1 for _, value in tail)
                    if status["state"].lower() != "playing" or status["script"] != guard or abs(status["positionSeconds"] - position) > 0.05:
                        raise RuntimeError(f"seek {index}: server acknowledgement did not match requested plateau")
                    sample = {"index": index, "seekPositionSeconds": position, "initialL0": before[-1][1],
                              "finalL0": tail[-1][1] if tail else None, "finalPlateauReached": reached,
                              "roundTripMs": (acknowledged-sent)*1000,
                              "onsetL0": onset[1] if onset else None,
                              "requestStartToOnsetMs": (onset[0]-sent)*1000 if onset else None,
                              "responseReceiptToOnsetMs": (onset[0]-acknowledged)*1000 if onset else None}
                    report["trials"].append(sample)
                    if not onset or not reached:
                        raise RuntimeError(f"seek {index}: did not observe both directed onset and final plateau")
                    if (index + 1) % 10 == 0:
                        print(f"Measured {index + 1}/{args.samples} seeks", flush=True)
                report["finalRouteReadback"] = soak.check_route(url, token, route)
                targets = api("output-targets")
                report["outputCounters"] = {key: targets[0][key] for key in
                                            ("failedFrames", "coalescedFrames", "supersededFrames", "reconnects")}
                if not targets[0]["connected"] or any(report["outputCounters"].values()):
                    raise RuntimeError("unexpected output connection or queue counters")
        finally:
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                report["failures"].append("server shutdown was not graceful")
    values = [sample["requestStartToOnsetMs"] for sample in report["trials"]]
    report.update(p50UpperBoundMs=nearest_rank(values, .5), p95UpperBoundMs=nearest_rank(values, .95),
                  maxUpperBoundMs=max(values))
    if report["p95UpperBoundMs"] > LIMIT_MS:
        report["failures"].append(f"measured request-start-to-onset p95 exceeds {LIMIT_MS:g} ms")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--samples", type=int, default=30)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if not 2 <= args.samples <= 200 or args.samples % 2:
        parser.error("--samples must be an even count from 2 to 200")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "linux-manual-internal-route-explicit-http-seek-tcp-onset",
              "startedAtUtc": datetime.now(timezone.utc).isoformat(), "updateRateHz": RATE,
              "p95LimitMs": LIMIT_MS, "requestedTrials": args.samples, "trialDwellSeconds": DWELL_SECONDS,
              "timestampBasis": "client-monotonic (HTTP request start, ack receipt, TCP receive chunk)",
              "trials": [], "failures": []}
    try:
        run(args, report)
    except Exception as error:
        report["failures"].append(f"{type(error).__name__}: {error}")
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    report["result"] = "fail" if report["failures"] else "pass"
    report["meetsExplicitSeekScenario"] = report["result"] == "pass" and len(report["trials"]) >= 30
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}", flush=True)
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
