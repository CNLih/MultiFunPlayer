#!/usr/bin/env python3
"""Run a repeatable headless playback/output soak and write JSON evidence.

The harness is Linux-oriented and intentionally keeps the server process and
all four storage roots in a temporary directory. A short duration is useful
for CI smoke checks; the default is the eight-hour release soak from the
migration plan. It does not claim container, fnOS, hardware, or ARM coverage.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import signal
import socket
import statistics
import subprocess
import tempfile
import time
import re
import threading
import urllib.error
import urllib.request
from collections import Counter
from contextlib import nullcontext
from datetime import datetime, timezone
from pathlib import Path
from typing import Any



class TcpProbe:
    """Measure actual newline-delimited TCode received on an isolated loopback socket."""

    axis = re.compile(rb"[A-Z][0-9]([0-9]{3,8})(?:I([0-9]+))?")

    def __init__(self, rate: int):
        self.listener = socket.socket()
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(2)
        self.listener.settimeout(0.2)
        self.port = self.listener.getsockname()[1]
        self.period_ms = 1000 / rate
        self.measure_after_ns = None
        self.measure_until_ns = None
        self.stopping = threading.Event()
        self.thread = threading.Thread(target=self.receive, daemon=True)
        self.first = self.last = None
        self.frames = self.invalid = self.connections = 0
        self.max_interval_ms = 0.0
        self.deviations: Counter[int] = Counter()
        self.l0_values: set[int] = set()
        self.l0_frames = self.l0_transitions = 0
        self.last_l0 = None
        self.l0_interval_ms: Counter[int] = Counter()
        self.l0_without_interval = 0
        self.error = None

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.finish()

    def finish(self):
        if not self.thread.is_alive() and self.listener.fileno() < 0:
            return
        self.stopping.set()
        self.thread.join(timeout=2)
        self.listener.close()
        if self.thread.is_alive():
            raise RuntimeError("TCP probe did not stop")

    def receive(self):
        try:
            while not self.stopping.is_set():
                try:
                    conn, _ = self.listener.accept()
                except TimeoutError:
                    continue
                self.connections += 1
                with conn:
                    conn.settimeout(0.2)
                    pending = b""
                    while not self.stopping.is_set():
                        try:
                            data = conn.recv(8192)
                        except TimeoutError:
                            continue
                        if not data:
                            if pending:
                                self.invalid += 1
                            break
                        received = time.monotonic_ns()
                        *lines, pending = (pending + data).split(b"\n")
                        for line in lines:
                            self.record(line, received)
                        if len(pending) > 4096:
                            raise ValueError("oversized unterminated TCode frame")
        except (OSError, ValueError) as error:
            self.error = str(error)

    def record(self, line: bytes, received_ns: int):
        if (self.measure_after_ns is None or received_ns < self.measure_after_ns
                or (self.measure_until_ns is not None and received_ns >= self.measure_until_ns)):
            return
        tokens = line.split()
        matches = [self.axis.fullmatch(token) for token in tokens]
        if not tokens or not all(matches) or len({token[:2] for token in tokens}) != len(tokens):
            self.invalid += 1
            return
        for token, match in zip(tokens, matches):
            if token.startswith(b"L0"):
                current = int(match[1])
                self.l0_values.add(current)
                self.l0_frames += 1
                if match[2] is None:
                    self.l0_without_interval += 1
                else:
                    # Bound the histogram even for malformed/unexpected large intervals.
                    bucket = min(10_001, int(match[2]) if len(match[2]) <= 5 else 10_001)
                    self.l0_interval_ms[bucket] += 1
                if self.last_l0 is not None and self.last_l0 != current:
                    self.l0_transitions += 1
                self.last_l0 = current
        if self.last is None:
            self.first = received_ns
        else:
            interval = (received_ns - self.last) / 1e6
            self.max_interval_ms = max(self.max_interval_ms, interval)
            # 0.1 ms upper-bound buckets, with a bounded overflow bucket.
            self.deviations[min(10_001, math.ceil(abs(interval - self.period_ms) * 10))] += 1
        self.last = received_ns
        self.frames += 1

    def summary(self) -> dict[str, Any]:
        def quantile(q: float) -> float | None:
            if self.frames < 2:
                return None
            count = 0
            for bucket, frequency in sorted(self.deviations.items()):
                count += frequency
                if count >= math.ceil((self.frames - 1) * q):
                    return bucket / 10
            return None

        return {
            "validFrames": self.frames, "invalidFrames": self.invalid, "connections": self.connections,
            "distinctL0Values": len(self.l0_values), "error": self.error,
            "l0Frames": self.l0_frames, "l0Transitions": self.l0_transitions,
            "l0IntervalMillisecondsHistogram": dict(sorted(self.l0_interval_ms.items())),
            "l0WithoutInterval": self.l0_without_interval,
            "l0Minimum": min(self.l0_values, default=None), "l0Maximum": max(self.l0_values, default=None),
            "observedHz": (self.frames - 1) * 1e9 / (self.last - self.first)
            if self.last is not None and self.last > self.first else None,
            "intervalAbsDeviationP95Ms": quantile(0.95), "intervalAbsDeviationP99Ms": quantile(0.99),
            "maxIntervalMs": self.max_interval_ms, "timestampBasis": "receive-chunk-monotonic",
            "measurementEndBounded": self.measure_until_ns is not None,
        }


def tcp_failures(summary: dict[str, Any], duration: float, rate: int, require_timing: bool) -> list[str]:
    failures = []
    if summary["validFrames"] <= 1 or summary["distinctL0Values"] <= 1:
        failures.append("TCP receiver did not observe changing L0 playback")
    if summary["invalidFrames"] or summary["connections"] != 1 or summary["error"]:
        failures.append("TCP receiver observed malformed frames, unexpected connections or an error")
    if require_timing:
        observed = summary["observedHz"]
        if observed is None or abs(observed - rate) > rate * 0.01:
            failures.append("TCP frequency is outside ±1% of requested rate")
        if summary["validFrames"] < duration * rate * 0.99:
            failures.append("TCP receiver observed fewer than 99% of scheduled frames")
        for field, limit in (("intervalAbsDeviationP95Ms", 5), ("intervalAbsDeviationP99Ms", 20),
                             ("maxIntervalMs", 100)):
            if summary[field] is None or summary[field] > limit:
                failures.append(f"TCP {field} exceeds {limit} ms")
    return failures

def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        return int(listener.getsockname()[1])


def request_json(base_url: str, path: str, token: str | None = None,
                 method: str = "GET", payload: dict[str, Any] | None = None) -> Any:
    body = None if payload is None else json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(base_url + path, data=body, method=method)
    if body is not None:
        request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(request, timeout=5) as response:
            raw = response.read()
            return json.loads(raw.decode("utf-8")) if raw else None
    except urllib.error.HTTPError as error:
        detail = error.read().decode("utf-8", errors="replace")
        raise RuntimeError(f"{method} {path} returned HTTP {error.code}: {detail}") from error
    except urllib.error.URLError as error:
        raise RuntimeError(f"{method} {path} failed: {error.reason}") from error


def wait_for_live(base_url: str, timeout_seconds: float) -> None:
    deadline = time.monotonic() + timeout_seconds
    last_error: Exception | None = None
    while time.monotonic() < deadline:
        try:
            response = request_json(base_url, "/health/live")
            if response.get("status") == "live":
                return
        except (RuntimeError, AttributeError) as error:
            last_error = error
        time.sleep(0.1)
    raise RuntimeError(f"server did not become live: {last_error}")


def process_metrics(pid: int) -> tuple[int | None, float | None]:
    """Return RSS bytes and process CPU seconds on Linux, if still available."""
    try:
        status = Path(f"/proc/{pid}/status").read_text(encoding="utf-8")
        rss_bytes = None
        for line in status.splitlines():
            if line.startswith("VmRSS:"):
                rss_bytes = int(line.split()[1]) * 1024
                break

        stat = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8")
        tail = stat[stat.rfind(")") + 2:].split()
        clock_ticks = os.sysconf(os.sysconf_names["SC_CLK_TCK"])
        cpu_seconds = (int(tail[11]) + int(tail[12])) / clock_ticks
        return rss_bytes, cpu_seconds
    except (FileNotFoundError, IndexError, OSError, ValueError):
        return None, None


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def repository_revision(root: Path) -> str | None:
    """Return the checked-out revision when the harness runs from a Git tree."""
    try:
        completed = subprocess.run(
            ["git", "rev-parse", "--verify", "HEAD"],
            cwd=root,
            check=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    revision = completed.stdout.strip()
    return revision or None


def percentile(values: list[float], fraction: float) -> float | None:
    if not values:
        return None
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, math.ceil(fraction * len(ordered)) - 1))
    return ordered[index]


def coalesced_frame_count(output: dict[str, Any]) -> int:
    """Read the canonical count while accepting the schema-v1 alias."""
    return output.get("coalescedFrames", output.get("droppedFrames", 0))


def stop_process(process: subprocess.Popen[Any]) -> bool:
    if process.poll() is not None:
        return process.returncode == 0
    try:
        process.send_signal(signal.SIGINT)
        process.wait(timeout=15)
    except (OSError, subprocess.TimeoutExpired):
        process.terminate()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=10)
    return process.returncode == 0


def evaluate_acceptance(report: dict[str, Any],
                        max_revision_interval_ms: float | None = None,
                        max_dropped_frames: int | None = None,
                        *, max_coalesced_frames: int | None = None,
                        min_duration_seconds: float | None = None) -> dict[str, Any]:
    """Evaluate only observable soak invariants; keep performance budgets explicit."""
    if (max_coalesced_frames is not None and max_dropped_frames is not None
            and max_coalesced_frames != max_dropped_frames):
        raise ValueError("coalesced and historical dropped-frame budgets must match")
    coalescing_budget = (max_coalesced_frames
                         if max_coalesced_frames is not None else max_dropped_frames)
    output = report.get("output", {})
    failures: list[str] = []
    if output.get("sentFrames", 0) <= 0:
        failures.append("no output frames were sent")
    if output.get("failedFrames", 0) != 0:
        failures.append("output sink reported failed frames")
    # ``droppedFrames`` is the historical API name for rate-limited samples.
    # Prefer the explicit report field while accepting older evidence files.
    coalesced_frames = coalesced_frame_count(output)
    if coalescing_budget is not None and coalesced_frames > coalescing_budget:
        failures.append(
            f"output sink coalesced {coalesced_frames} frames (budget {coalescing_budget})"
        )
    if report.get("finalSampleCaptured") is False:
        failures.append("final server counters were not captured")
    if report.get("gracefulStop") is not True:
        failures.append("server did not stop gracefully")
    duration_seconds = report.get("durationSeconds")
    if (min_duration_seconds is not None
            and (duration_seconds is None or duration_seconds < min_duration_seconds)):
        failures.append(
            f"playback duration {duration_seconds!r} seconds is below "
            f"minimum {min_duration_seconds:g} seconds"
        )

    interval = report.get("revisionIntervalMilliseconds", {})
    p95 = interval.get("p95") if isinstance(interval, dict) else None
    if max_revision_interval_ms is not None and (p95 is None or p95 > max_revision_interval_ms):
        failures.append(
            f"revision interval p95 exceeds {max_revision_interval_ms:g} ms"
        )
    return {
        "passed": not failures,
        "failures": failures,
        "maxRevisionIntervalMilliseconds": max_revision_interval_ms,
        "observedRevisionIntervalP95Milliseconds": p95,
        "maxCoalescedFrames": coalescing_budget,
        # Keep the historical report field for schema-v1 consumers.
        "maxDroppedFrames": coalescing_budget,
        "observedDroppedFrames": output.get("droppedFrames", coalesced_frames),
        "observedCoalescedFrames": coalesced_frames,
        "minDurationSeconds": min_duration_seconds,
        "observedDurationSeconds": duration_seconds,
    }



ROUTED_SCRIPT_ID = "portable-soak-routed.funscript"
CLOCK_SCRIPT_NAME = "portable-soak-clock-guard.funscript"
ROUTED_SOURCE_ID = "portable-soak-internal"


def script_fixture(duration_ms: int, varied: bool) -> dict[str, Any]:
    if varied:
        return {"actions": [{"at": t, "pos": 20 if index % 2 == 0 else 80}
                            for index, t in enumerate(range(0, duration_ms + 2000, 2000))]}
    return {"actions": [{"at": 0, "pos": 0}, {"at": duration_ms, "pos": 100}]}


def route_matches(actual: Any, expected: dict[str, Any]) -> bool:
    return (isinstance(actual, list) and len(actual) == 1 and isinstance(actual[0], dict)
            and all(actual[0].get(key) == value for key, value in expected.items()))


def check_route(base_url: str, token: str, expected: dict[str, Any]) -> list:
    actual = request_json(base_url, "/api/v1/runtime/routes", token)
    if not route_matches(actual, expected):
        raise RuntimeError(f"Runtime route readback did not match expected binding: {actual!r}")
    return actual


def check_routed_wire(tcp: dict[str, Any]) -> list[str]:
    low, high = tcp.get("l0Minimum"), tcp.get("l0Maximum")
    count, transitions = tcp.get("l0Frames"), tcp.get("l0Transitions")
    if (type(count) is not int or count < 2 or count != tcp.get("validFrames")
        or type(low) is not int or type(high) is not int or not 1999 <= low < high <= 8000
        or type(transitions) is not int or not math.ceil((count - 1) * 0.9) <= transitions <= count - 1):
        return ["TCP L0 did not follow the changing routed fixture in its 20–80% range"]
    return []

def run(args: argparse.Namespace) -> dict[str, Any]:
    token = "portable-soak-token-1234567890"
    port = args.port or free_port()
    server = Path(args.server).resolve()
    min_duration_seconds = getattr(args, "min_duration_seconds", None)
    rate = args.update_rate_hz
    engine_rate = getattr(args, "engine_tick_hz", None) or rate
    warmup = args.warmup_seconds
    target_id = f"portable-soak-{args.protocol}"
    if not server.is_file():
        raise FileNotFoundError(f"server DLL does not exist: {server}")
    repository_root = Path(__file__).resolve().parents[1]

    report: dict[str, Any] = {
        "schemaVersion": 1,
        "durationSecondsRequested": args.duration_seconds,
        "pollSeconds": args.poll_seconds,
        "outputProtocol": args.protocol,
        "playbackPath": "unverified" if args.routed else "global-player",
        "updateRateHz": rate,
        "engineTickHz": engine_rate,
        "warmupSeconds": warmup,
        "maxRevisionIntervalMilliseconds": args.max_revision_interval_ms,
        "maxCoalescedFrames": (args.max_coalesced_frames
                                if args.max_coalesced_frames is not None
                                else args.max_dropped_frames),
        # Keep the historical report field for schema-v1 consumers.
        "maxDroppedFrames": (args.max_coalesced_frames
                              if args.max_coalesced_frames is not None
                              else args.max_dropped_frames),
        "minDurationSeconds": min_duration_seconds,
        "server": str(server),
        "buildEvidence": {
            "repositoryRevision": repository_revision(repository_root),
            "productAssemblySha256": {assembly.name: sha256_file(assembly)
                                      for assembly in sorted(server.parent.glob("MultiFunPlayer.*.dll"))},
            "serverAssemblySha256": sha256_file(server),
            "serverAssemblyBytes": server.stat().st_size,
        },
        "startedAtUtc": datetime.now(timezone.utc).isoformat(),
        "samples": [],
    }
    receiver = TcpProbe(rate) if args.protocol == "tcp" else nullcontext(None)
    with tempfile.TemporaryDirectory(prefix="mfp-portable-soak-") as root_name, receiver as probe:
        root = Path(root_name)
        environment = {key: value for key, value in os.environ.items() if not key.startswith(("MFP_", "TRIM_"))}
        environment.update({
            "ASPNETCORE_URLS": f"http://127.0.0.1:{port}",
            "MFP_AUTH_TOKEN": token,
            "MFP_CONFIG_ROOT": str(root / "config"),
            "MFP_KEYS_ROOT": str(root / "keys"),
            "MFP_SCRIPTS_ROOT": str(root / "scripts"),
            "MFP_LOGS_ROOT": str(root / "logs"),
            "MFP_TICK_HZ": str(engine_rate),
            "MFP_PLAYBACK_PROFILE": "portable",
        })
        server_log = root / "server.log"
        with server_log.open("w", encoding="utf-8") as log:
            process = subprocess.Popen(
                [args.dotnet, str(server)],
                cwd=server.parent,
                env=environment,
                stdout=log,
                stderr=subprocess.STDOUT,
            )
        base_url = f"http://127.0.0.1:{port}"
        graceful_stop = False
        started: float | None = None
        try:
            wait_for_live(base_url, args.startup_timeout_seconds)
            capabilities = request_json(base_url, "/api/v1/capabilities", token)
            if capabilities.get("tickHz") != engine_rate:
                raise RuntimeError("Capabilities did not read back the selected engine tick rate.")
            target = request_json(base_url, "/api/v1/output-targets", token, "POST", {
                "id": target_id,
                "name": "Portable soak output",
                "protocol": args.protocol,
                "endpoint": f"127.0.0.1:{probe.port}" if probe else "portable-soak.tcode",
                "enabled": True,
                "autoConnect": True,
                "updateRateHz": rate,
            })
            if target.get("updateRateHz") != rate or target.get("connected") is not True:
                raise RuntimeError("Output target did not connect with the selected rate.")
            duration_ms = max(10_000, math.ceil((args.duration_seconds + warmup) * 1000) + 10_000)
            fixture = script_fixture(duration_ms, varied=probe is not None)
            expected_route = None
            global_script_name = "portable-soak.funscript"
            global_fixture = fixture
            if args.routed:
                global_script_name = CLOCK_SCRIPT_NAME
                global_fixture = {"actions": [{"at": 0, "pos": 5}, {"at": duration_ms, "pos": 5}]}
                fixture_text = json.dumps(fixture, separators=(",", ":"))
                uploaded = request_json(base_url, "/api/v1/scripts", token, "POST", {
                    "id": ROUTED_SCRIPT_ID, "content": fixture_text,
                })
                if not uploaded or uploaded.get("id") != ROUTED_SCRIPT_ID:
                    raise RuntimeError("The routed fixture was not stored under its expected script ID.")
                source = request_json(base_url, "/api/v1/media-sources", token, "POST", {
                    "id": ROUTED_SOURCE_ID, "name": "Isolated Internal clock", "kind": "internal",
                    "endpoint": "", "enabled": True, "autoConnect": True,
                })
                if not source or source.get("kind") != "internal" or source.get("connected") is not True:
                    raise RuntimeError("The Internal media source did not connect.")
                request_json(base_url, "/api/v1/device-axes/L0", token, "PUT", {
                    "minimum": 0, "maximum": 1, "interpolation": "Linear",
                })
                expected_route = {"sourceId": ROUTED_SOURCE_ID, "outputIds": [target_id],
                                  "scriptId": ROUTED_SCRIPT_ID, "scriptMatchMode": "manual", "loopEnabled": False}
                request_json(base_url, "/api/v1/runtime/routes", token, "PUT", {"routes": [expected_route]})
                start_route = check_route(base_url, token, expected_route)
                report["routeProof"] = {
                    "expected": expected_route, "startupReadback": start_route, "successfulChecks": 1,
                    "fixtureSha256": hashlib.sha256(fixture_text.encode()).hexdigest(),
                    "fixtureActions": len(fixture["actions"]), "globalClockScript": CLOCK_SCRIPT_NAME,
                    "globalGuardValuePercent": 5,
                }
            loaded = request_json(base_url, "/api/v1/scripts/load", token, "POST", {
                "name": global_script_name, "axis": "L0", "content": global_fixture,
            })
            if expected_route is not None:
                if loaded.get("script") != CLOCK_SCRIPT_NAME:
                    raise RuntimeError("The global player was not loaded with the independent clock guard.")
                report["playbackPath"] = "manual-runtime-route"
                print(f"Runtime route verified: {ROUTED_SOURCE_ID} -> {target_id}; fixture {ROUTED_SCRIPT_ID}; independent 5% clock guard", flush=True)
            request_json(base_url, "/api/v1/player/play", token, "POST", {})

            started = time.monotonic()
            if probe:
                probe.measure_after_ns = time.monotonic_ns() + int(warmup * 1e9)
                probe.measure_until_ns = probe.measure_after_ns + int(args.duration_seconds * 1e9)
            print(f"Soak running: {args.protocol} {rate} Hz; {warmup:g}s warmup, {args.duration_seconds:g}s measured", flush=True)
            report["playbackStartedAtUtc"] = datetime.now(timezone.utc).isoformat()
            previous: tuple[float, int] | None = None
            revision_intervals: list[float] = []
            next_progress = started + 60
            while time.monotonic() - started < args.duration_seconds + warmup:
                observed_at = time.monotonic()
                status = request_json(base_url, "/api/v1/status", token)
                if expected_route is not None:
                    check_route(base_url, token, expected_route)
                    report["routeProof"]["successfulChecks"] += 1
                    if status.get("script") != CLOCK_SCRIPT_NAME or status.get("state", "").casefold() != "playing":
                        raise RuntimeError("The independent clock guard changed or stopped during the run.")
                targets = request_json(base_url, "/api/v1/output-targets", token)
                target = next(item for item in targets if item["id"] == target_id)
                rss_bytes, cpu_seconds = process_metrics(process.pid)
                if previous is not None:
                    wall_delta = observed_at - previous[0]
                    revision_delta = int(status["revision"]) - previous[1]
                    if revision_delta > 0:
                        revision_intervals.extend([wall_delta / revision_delta] * revision_delta)
                previous = (observed_at, int(status["revision"]))
                report["samples"].append({
                    "elapsedSeconds": observed_at - started,
                    "observedAtUtc": datetime.now(timezone.utc).isoformat(),
                    "revision": status["revision"],
                    "state": status["state"],
                    "positionSeconds": status["positionSeconds"],
                    "sentFrames": target["sentFrames"],
                    "droppedFrames": target.get("droppedFrames", coalesced_frame_count(target)),
                    "coalescedFrames": coalesced_frame_count(target),
                    "failedFrames": target["failedFrames"],
                    "supersededFrames": target.get("supersededFrames", 0),
                    "reconnects": target["reconnects"],
                    "rssBytes": rss_bytes,
                    "cpuSeconds": cpu_seconds,
                })
                if observed_at >= next_progress:
                    received = f"; TCP measured {probe.frames}" if probe else ""
                    print(f"Soak progress: {observed_at - started:.1f}s; queued {target['sentFrames']}; "
                          f"failed {target['failedFrames']}{received}", flush=True)
                    next_progress = observed_at + 60
                time.sleep(min(args.poll_seconds, max(0, started + warmup + args.duration_seconds - time.monotonic())))

            # Capture one bounded snapshot immediately before shutdown so a
            # worker fault between the last scheduled poll and SIGINT is not
            # silently omitted from the final counters.
            report["finalSampleCaptured"] = False
            try:
                observed_at = time.monotonic()
                final_status = request_json(base_url, "/api/v1/status", token)
                if expected_route is not None:
                    report["routeProof"]["finalReadback"] = check_route(base_url, token, expected_route)
                    report["routeProof"]["successfulChecks"] += 1
                    if final_status.get("script") != CLOCK_SCRIPT_NAME or final_status.get("state", "").casefold() != "playing":
                        raise RuntimeError("The independent clock guard changed or stopped before shutdown.")
                final_targets = request_json(base_url, "/api/v1/output-targets", token)
                final_target = next(item for item in final_targets if item["id"] == target_id)
                final_rss_bytes, final_cpu_seconds = process_metrics(process.pid)
                if report["samples"]:
                    report["samples"][-1].update({
                        "elapsedSeconds": observed_at - started,
                        "observedAtUtc": datetime.now(timezone.utc).isoformat(),
                        "revision": final_status["revision"],
                        "state": final_status["state"],
                        "positionSeconds": final_status["positionSeconds"],
                        "sentFrames": final_target["sentFrames"],
                        "droppedFrames": final_target.get("droppedFrames", coalesced_frame_count(final_target)),
                        "coalescedFrames": coalesced_frame_count(final_target),
                        "failedFrames": final_target["failedFrames"],
                        "supersededFrames": final_target.get("supersededFrames", 0),
                        "reconnects": final_target["reconnects"],
                        "rssBytes": final_rss_bytes,
                        "cpuSeconds": final_cpu_seconds,
                    })
                    report["finalSampleCaptured"] = True
            except (RuntimeError, KeyError, StopIteration, TypeError) as error:
                report["finalSampleError"] = str(error)

            report["playbackEndedAtUtc"] = datetime.now(timezone.utc).isoformat()
            report["durationSeconds"] = round(max(0, time.monotonic() - started - warmup), 3)
            graceful_stop = stop_process(process)
            report["gracefulStop"] = graceful_stop
            output = report["samples"][-1] if report["samples"] else {}
            report["result"] = "pass" if output.get("sentFrames", 0) > 0 and output.get("failedFrames", 0) == 0 else "fail"
            coalesced_frames = coalesced_frame_count(output)
            report["output"] = {
                "sentFrames": output.get("sentFrames", 0),
                # Keep the old API-shaped field for consumers of schema v1.
                "droppedFrames": output.get("droppedFrames", coalesced_frames),
                "coalescedFrames": coalesced_frames,
                "failedFrames": output.get("failedFrames", 0),
                "supersededFrames": output.get("supersededFrames", 0),
                "reconnects": output.get("reconnects", 0),
            }
            report["process"] = {
                "peakRssBytes": max((sample["rssBytes"] or 0 for sample in report["samples"]), default=0),
                "cpuSeconds": output.get("cpuSeconds"),
                "gracefulStop": graceful_stop,
            }
            report["revisionIntervalMilliseconds"] = {
                "samples": len(revision_intervals),
                "mean": statistics.fmean(revision_intervals) * 1000 if revision_intervals else None,
                "min": min(revision_intervals) * 1000 if revision_intervals else None,
                "max": max(revision_intervals) * 1000 if revision_intervals else None,
                "p95": percentile(revision_intervals, 0.95) * 1000 if revision_intervals else None,
                "stdev": statistics.pstdev(revision_intervals) * 1000 if len(revision_intervals) > 1 else None,
            }
            report["acceptance"] = evaluate_acceptance(
                report, args.max_revision_interval_ms,
                max_dropped_frames=args.max_dropped_frames,
                max_coalesced_frames=args.max_coalesced_frames,
                min_duration_seconds=min_duration_seconds)
            if probe:
                probe.finish()
                report["tcp"] = probe.summary()
                report["acceptance"]["failures"].extend(tcp_failures(
                    report["tcp"], args.duration_seconds, rate, args.require_tcp_timing))
                if args.routed:
                    report["acceptance"]["failures"].extend(check_routed_wire(report["tcp"]))
                report["acceptance"]["passed"] = not report["acceptance"]["failures"]
            if args.max_rss_mib is not None:
                peak = report["process"]["peakRssBytes"]
                if not peak or peak > args.max_rss_mib * 1024 ** 2:
                    report["acceptance"]["failures"].append(f"measured peak RSS missing or above {args.max_rss_mib:g} MiB")
                report["acceptance"]["passed"] = not report["acceptance"]["failures"]
            report["result"] = "pass" if report["acceptance"]["passed"] else "fail"
        except Exception as error:
            graceful_stop = stop_process(process)
            report["result"] = "error"
            report["error"] = str(error)
            if started is not None:
                report["playbackEndedAtUtc"] = datetime.now(timezone.utc).isoformat()
                report["durationSeconds"] = round(max(0, time.monotonic() - started - warmup), 3)
            report["serverLogTail"] = server_log.read_text(encoding="utf-8", errors="replace")[-4000:]
        finally:
            report["gracefulStop"] = graceful_stop
            if process.poll() is None:
                stop_process(process)

    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", default="Source/MultiFunPlayer.Server/bin/Release/net10.0/MultiFunPlayer.Server.dll")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--duration-seconds", type=float, default=8 * 60 * 60)
    parser.add_argument("--poll-seconds", type=float, default=1.0)
    parser.add_argument("--max-rss-mib", type=float, help="optional peak Server RSS budget")
    parser.add_argument("--max-revision-interval-ms", type=float,
                        help="optional p95 revision interval budget")
    parser.add_argument("--max-coalesced-frames", type=int,
                        help="optional rate-limited/coalesced sample budget")
    parser.add_argument("--max-dropped-frames", type=int,
                        help="deprecated alias for --max-coalesced-frames")
    parser.add_argument("--min-duration-seconds", type=float,
                        help="optional minimum measured playback duration")
    parser.add_argument("--startup-timeout-seconds", type=float, default=30.0)
    parser.add_argument("--protocol", choices=("file", "tcp"), default="file")
    parser.add_argument("--update-rate-hz", type=int, default=20)
    parser.add_argument("--engine-tick-hz", type=int, help="engine rate; defaults to the selected target rate")
    parser.add_argument("--warmup-seconds", type=float, default=0)
    parser.add_argument("--require-tcp-timing", action="store_true")
    parser.add_argument("--routed", action="store_true", help="drive the target through a manual Internal source route")
    parser.add_argument("--port", type=int, default=0)
    parser.add_argument("--output", type=Path, default=Path("artifacts/soak/portable-soak.json"))
    args = parser.parse_args()
    if not 1 <= args.update_rate_hz <= 333:
        parser.error("update rate must be between 1 and 333 Hz")
    if args.engine_tick_hz is not None and not args.update_rate_hz <= args.engine_tick_hz <= 333:
        parser.error("engine rate must be at least the target rate and at most 333 Hz")
    if not math.isfinite(args.warmup_seconds) or args.warmup_seconds < 0:
        parser.error("warmup must be finite and non-negative")
    if args.routed and args.protocol != "tcp":
        parser.error("--routed requires TCP so the independent route can be verified on the wire")
    if args.require_tcp_timing and args.protocol != "tcp":
        parser.error("--require-tcp-timing requires TCP output")
    if not all(math.isfinite(t) and t > 0 for t in (args.duration_seconds, args.poll_seconds)):
        parser.error("duration and poll intervals must be positive")
    if args.max_rss_mib is not None and (not math.isfinite(args.max_rss_mib) or args.max_rss_mib <= 0):
        parser.error("peak RSS budget must be finite and positive")
    if args.max_revision_interval_ms is not None and args.max_revision_interval_ms <= 0:
        parser.error("revision interval budget must be positive")
    if args.min_duration_seconds is not None and args.min_duration_seconds <= 0:
        parser.error("minimum duration must be positive")
    if args.max_coalesced_frames is not None and args.max_coalesced_frames < 0:
        parser.error("coalesced-frame budget must not be negative")
    if args.max_dropped_frames is not None and args.max_dropped_frames < 0:
        parser.error("dropped-frame budget must not be negative")
    if (args.max_coalesced_frames is not None and args.max_dropped_frames is not None
            and args.max_coalesced_frames != args.max_dropped_frames):
        parser.error("coalesced and historical dropped-frame budgets must match")
    report = run(args)
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(f"Soak result: {report.get('result', 'error')} -> {output}")
    return 0 if report.get("result") == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
