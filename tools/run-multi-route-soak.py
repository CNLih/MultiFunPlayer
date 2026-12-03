#!/usr/bin/env python3
"""Validate concurrent manual Internal routes over four distinct Linux TCP streams.

This is the native-Linux four-route scheduling portion of A08, not a fnOS,
independent external media clock, browser, or hardware test.
"""
from __future__ import annotations

import argparse
from contextlib import ExitStack
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
import math
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import time


SPEC = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
RATE = 100
STOP_SETTLE_SECONDS = 15  # Default home delay + travel + sync may exceed 8 s.
BANDS = ((10, 25), (30, 45), (50, 65), (70, 85))
COUNTERS = ("sentFrames", "coalescedFrames", "failedFrames", "supersededFrames", "reconnects")


class WindowProbe(soak.TcpProbe):
    def __init__(self, rate, capture_raw=False):
        super().__init__(rate)
        self.measurement_window = None
        self.idle_window = None
        self.idle_lines = 0
        self.raw = [] if capture_raw else None

    def record(self, line, received_ns):
        idle = self.idle_window
        if idle is not None and idle[0] <= received_ns < idle[1]:
            self.idle_lines += 1
            if self.raw is not None:
                self.raw.append(('stop', received_ns - idle[0], line))
        window = self.measurement_window
        if window is not None and window[0] <= received_ns < window[1]:
            if self.raw is not None:
                self.raw.append(('measure', received_ns - window[0], line))
            super().record(line, received_ns)

    def write_trace(self, target):
        if self.raw is None:
            raise RuntimeError('raw capture was not enabled')
        with target.open('xb') as stream:
            for phase, offset, line in self.raw:
                stream.write(f'{phase}\t{offset}\t{line.hex()}\n'.encode('ascii'))
        return {'file': target.name, 'sha256': soak.sha256_file(target), 'records': len(self.raw)}


def check_bands(wire, band):
    lo, hi = wire["l0Minimum"], wire["l0Maximum"]
    count = wire["validFrames"]
    # TCode maps normalized [0, 1] to integer [0, 9999].
    if (count < 2 or wire["l0Frames"] != count or lo is None or hi is None
            or not (band[0] * 100 - 1 <= lo < hi <= band[1] * 100)
            or wire["l0Transitions"] < math.ceil(0.9 * (count - 1))):
        return [f"L0 did not stay in its unique changing {band[0]}–{band[1]}% route band"]
    return []


def matches_routes(actual, expected):
    if not isinstance(actual, list) or len(actual) != len(expected):
        return False
    by_id = {route.get("sourceId"): route for route in actual if isinstance(route, dict)}
    return all(all(by_id.get(route["sourceId"], {}).get(key) == value for key, value in route.items())
               for route in expected)


def run(args, report):
    server = args.server.resolve(strict=True)
    report["assemblySha256"] = {asm.name: soak.sha256_file(asm)
                                for asm in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    report["harnessSha256"] = {file.name: soak.sha256_file(file) for file in
                               (Path(__file__), Path(__file__).with_name("run-portable-soak.py"))}
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-multi-route-")))
        probes = [stack.enter_context(WindowProbe(RATE, args.raw_trace)) for _ in BANDS]
        token = secrets.token_urlsafe(24)
        url = f"http://127.0.0.1:{soak.free_port()}"
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=url, MFP_AUTH_TOKEN=token, MFP_TICK_HZ=str(RATE), MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "scripts", "keys", "logs")})
        with args.output.with_suffix(".server.log").open("wb") as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env,
                                       stdout=log, stderr=subprocess.STDOUT)

        def api(path, method="GET", body=None):
            return soak.request_json(url, "/api/v1/" + path, token, method, body)

        def snapshot():
            targets = {item["id"]: item for item in api("output-targets")}
            return {target: {field: targets[target][field] for field in ("connected", *COUNTERS)}
                    for target in target_ids}

        failures = report["failures"]
        target_ids = []
        expected = []
        fixtures = {}
        checks = 0
        span = math.ceil(1000 * (args.warmup_seconds + args.duration_seconds)) + 10_000
        try:
            soak.wait_for_live(url, 20)
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            for i, (probe, band) in enumerate(zip(probes, BANDS), 1):
                source_id, target_id, script_id = f"internal-{i}", f"tcp-{i}", f"band-{i}.funscript"
                target = api("output-targets", "POST", {"id": target_id, "name": target_id, "protocol": "tcp",
                             "endpoint": f"127.0.0.1:{probe.port}", "enabled": True, "autoConnect": True,
                             "updateRateHz": RATE})
                source = api("media-sources", "POST", {"id": source_id, "name": source_id, "kind": "internal",
                             "endpoint": "", "enabled": True, "autoConnect": True})
                if not target["connected"] or not source["connected"] or source["kind"] != "internal":
                    raise RuntimeError(f"source or TCP target did not connect for route {i}")
                text = json.dumps({"actions": [{"at": t, "pos": band[n % 2]}
                                               for n, t in enumerate(range(0, span + 2000, 2000))]},
                                  separators=(",", ":"))
                if api("scripts", "POST", {"id": script_id, "content": text})["id"] != script_id:
                    raise RuntimeError(f"unexpected script ID for route {i}")
                fixtures[script_id] = {"sha256": hashlib.sha256(text.encode()).hexdigest(), "l0BandPercent": band}
                target_ids.append(target_id)
                expected.append({"sourceId": source_id, "outputIds": [target_id], "scriptId": script_id,
                                 "scriptMatchMode": "manual", "loopEnabled": False})
            api("runtime/routes", "PUT", {"routes": expected})

            def check_routes():
                nonlocal checks
                actual = api("runtime/routes")
                if not matches_routes(actual, expected):
                    raise RuntimeError(f"route readback mismatch: {actual!r}")
                checks += 1
                return actual

            report.update(routes=expected, fixtures=fixtures, startupRouteReadback=check_routes())
            guard_name = "multi-route-clock-guard.funscript"
            api("scripts/load", "POST", {"name": guard_name, "axis": "L0",
                "content": {"actions": [{"at": 0, "pos": 5}, {"at": span, "pos": 5}]}})
            api("player/play", "POST", {})
            origin_ns = time.monotonic_ns()
            start_ns = origin_ns + int(args.warmup_seconds * 1e9)
            end_ns = start_ns + int(args.duration_seconds * 1e9)
            for probe in probes:
                probe.measure_after_ns = start_ns
                probe.measurement_window = (start_ns, end_ns)
            samples = []
            report["samples"] = samples
            while True:
                status = api("status")
                if status["script"] != guard_name or status["state"].lower() != "playing":
                    raise RuntimeError("independent 5% global clock guard changed or stopped")
                check_routes()
                rss, _ = soak.process_metrics(process.pid)
                if rss is None:
                    raise RuntimeError("Linux RSS sample unavailable")
                targets = snapshot()
                if not all(target["connected"] for target in targets.values()):
                    raise RuntimeError("at least one TCP target disconnected")
                samples.append({"elapsedSeconds": (time.monotonic_ns() - origin_ns) / 1e9,
                                "rssBytes": rss, "targets": targets})
                remaining = (end_ns - time.monotonic_ns()) / 1e9
                if remaining <= 0:
                    break
                time.sleep(min(5, remaining))

            report["finalRouteReadback"] = check_routes()
            report["routeReadbackChecks"] = checks
            report["measurementCompleted"] = True
            report["peakServerRssBytes"] = max(sample["rssBytes"] for sample in samples)
            if report["peakServerRssBytes"] > 512 * 1024**2:
                failures.append("peak sampled Server RSS exceeded 512 MiB")
            for target in target_ids:
                for field in COUNTERS[1:]:
                    if any(sample["targets"][target][field] != 0 for sample in samples):
                        failures.append(f"{target}: unexpected {field}")

            api("player/stop", "POST", {})
            time.sleep(STOP_SETTLE_SECONDS)
            stopped_state = api("status")["state"]
            stopped_at = snapshot()
            idle_start = time.monotonic_ns() + 10_000_000
            idle_end = idle_start + 2_000_000_000
            for probe in probes:
                probe.idle_window = (idle_start, idle_end)
            time.sleep(max(0, (idle_end - time.monotonic_ns()) / 1e9))
            stopped_after = snapshot()
            report["postStop"] = {"settleSeconds": STOP_SETTLE_SECONDS, "sampleIntervalSeconds": 2,
                                  "playerState": stopped_state, "before": stopped_at, "after": stopped_after}
            if stopped_state.lower() != "stopped" or stopped_at != stopped_after:
                failures.append("target state or queue counters changed in the settled stop window")
        finally:
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                failures.append("Server did not stop gracefully")

        report["tcp"] = {}
        if args.raw_trace:
            report['rawTraceFormat'] = 'phase-tab-relative-receive-ns-tab-line-hex-v1'
            report['rawTcpTraces'] = {}
        for target, probe, band in zip(target_ids, probes, BANDS):
            probe.finish()
            wire = probe.summary()
            report["tcp"][target] = wire
            if args.raw_trace:
                report['rawTcpTraces'][target] = probe.write_trace(args.output.with_suffix(f'.{target}.wire.tsv'))
            report["postStop"].setdefault("tcpLines", {})[target] = probe.idle_lines
            if probe.idle_lines:
                failures.append(f"{target}: received lines in the settled stop window")
            failures.extend(f"{target}: {reason}" for reason in
                            soak.tcp_failures(wire, args.duration_seconds, RATE, True) + check_bands(wire, band))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--duration-seconds", type=float, default=600)
    parser.add_argument("--warmup-seconds", type=float, default=60)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument('--raw-trace', action='store_true', help='retain receive-chunk timestamps and exact TCode per route')
    args = parser.parse_args()
    if not all(math.isfinite(s) and s > 0 for s in (args.duration_seconds, args.warmup_seconds)):
        parser.error("duration and warmup must be finite and positive")
    if args.raw_trace and args.duration_seconds > 600:
        parser.error('--raw-trace currently buffers at most a ten-minute measurement in memory')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "native-linux-four-internal-routes-shared-clock-no-browser",
              "updateRateHz": RATE, "durationSeconds": args.duration_seconds, "warmupSeconds": args.warmup_seconds,
              "startedAtUtc": datetime.now(timezone.utc).isoformat(), "failures": []}
    try:
        run(args, report)
    except Exception as error:
        report["failures"].append(f"{type(error).__name__}: {error}")
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    report["result"] = "fail" if report["failures"] else "pass"
    report["meetsA08FourRouteDuration"] = (report["result"] == "pass" and args.duration_seconds >= 600
                                          and args.warmup_seconds >= 60)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}", flush=True)
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
