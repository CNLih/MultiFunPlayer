#!/usr/bin/env python3
"""Test whether a real Linux TCP peer replays old bytes after stopped reads and seek.

An independent loopback target keeps reading during the fault. FIONREAD before
seek proves which bytes were already waiting on the slow socket, regardless of
playback smoothing or timestamp estimates. This is not a hardware test.
"""
from __future__ import annotations

import argparse
from array import array
from contextlib import ExitStack
from datetime import datetime, timezone
import fcntl
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import select
import socket
import subprocess
import tempfile
import termios
import time


SPEC = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
L0 = re.compile(rb"L0([0-9]{4})(?:I[0-9]+)?")


def queued_bytes(sock):
    result = array("i", [0])
    fcntl.ioctl(sock, termios.FIONREAD, result, True)
    return result[0]


class Wire:
    def __init__(self, sock, *, allow_non_l0_line=None):
        self.sock = sock
        self.allow_non_l0_line = allow_non_l0_line
        self.other_axis_lines = 0
        self.tail = b""
        self.records = []
        self.raw = bytearray()

    def read(self):
        data = self.sock.recv(8192)
        if not data:
            raise ConnectionError("loopback TCP peer closed")
        stamp = time.monotonic()
        self.raw.extend(data)
        *lines, self.tail = (self.tail + data).split(b"\n")
        if len(self.tail) > 4096:
            raise ValueError("oversized unterminated TCP line")
        for line in lines:
            values = [int(match[1]) for field in line.split() if (match := L0.fullmatch(field))]
            if not values and self.allow_non_l0_line is not None and self.allow_non_l0_line.fullmatch(line):
                self.other_axis_lines += 1
                continue
            if len(values) != 1:
                raise ValueError(f"missing or ambiguous L0: {line!r}")
            self.records.append((stamp, values[0]))


def drain(until, *wires):
    sockets = {wire.sock: wire for wire in wires}
    while (remaining := until - time.monotonic()) > 0:
        for sock in select.select(sockets, [], [], remaining)[0]:
            sockets[sock].read()


def plateau(low, high):
    return {"actions": [{"at": t, "pos": value} for t, value in
                        ((0, low), (24000, low), (25000, high), (90000, high))]}


def runs_old_prefix(prefix, partial_at_stall):
    *lines, _ = prefix.split(b"\n")
    # Exclude the first line if its first bytes were consumed before the stall.
    return len(lines) - int(bool(lines) and partial_at_stall)


def run_case(server, dotnet, stall_seconds, output, report):
    token = secrets.token_urlsafe(24)
    base = f"http://127.0.0.1:{soak.free_port()}"
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-slow-real-tcp-")))
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "scripts", "keys", "logs")})
        listeners = []
        for i in range(2):
            sock = stack.enter_context(socket.socket())
            if i == 0:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024)
            sock.bind(("127.0.0.1", 0))
            sock.listen(1)
            sock.settimeout(5)
            listeners.append(sock)
        with output.with_suffix(f".{stall_seconds}s.server.log").open("wb") as log:
            process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env,
                                       stdout=log, stderr=subprocess.STDOUT)

        def api(path, method="GET", payload=None):
            return soak.request_json(base, "/api/v1/" + path, token, method, payload)

        def targets():
            return {out["id"]: {key: out[key] for key in
                    ("connected", "sentFrames", "coalescedFrames", "supersededFrames", "failedFrames", "reconnects")}
                    for out in api("output-targets")}

        try:
            soak.wait_for_live(base, 20)
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            routes = []
            for kind, listener, values in zip(("slow", "healthy"), listeners, ((20, 80), (30, 90))):
                src, dst, script = f"{kind}-internal", f"{kind}-tcp", f"{kind}.funscript"
                if not api("output-targets", "POST", {"id": dst, "name": dst, "protocol": "tcp",
                           "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "enabled": True,
                           "autoConnect": True, "updateRateHz": 100})["connected"]:
                    raise RuntimeError(f"{dst} not connected")
                if not api("media-sources", "POST", {"id": src, "name": src, "kind": "internal",
                           "endpoint": "", "enabled": True, "autoConnect": True})["connected"]:
                    raise RuntimeError(f"{src} not connected")
                if api("scripts", "POST", {"id": script, "content": json.dumps(plateau(*values))})["id"] != script:
                    raise RuntimeError(f"unexpected script ID for {kind}")
                routes.append({"sourceId": src, "outputIds": [dst], "scriptId": script,
                               "scriptMatchMode": "manual", "loopEnabled": False})
            api("runtime/routes", "PUT", {"routes": routes})
            actual = api("runtime/routes")
            if sorted(actual, key=lambda r: r["sourceId"]) != sorted(routes, key=lambda r: r["sourceId"]):
                raise RuntimeError(f"incorrect manual route readback: {actual!r}")
            report["routes"] = actual
            slow, healthy = [Wire(stack.enter_context(listener.accept()[0])) for listener in listeners]
            report["slowReceiveBufferBytes"] = slow.sock.getsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF)
            api("scripts/load", "POST", {"name": "slow-tcp-guard.funscript", "axis": "L0", "content": plateau(5, 5)})
            api("player/play", "POST", {})
            drain(time.monotonic() + 6, slow, healthy)
            if not (1998 <= slow.records[-1][1] <= 2001 and 2998 <= healthy.records[-1][1] <= 3001):
                raise RuntimeError("independent pre-seek routed plateaus not observed")
            report["beforeStall"] = targets()
            raw_offset = len(slow.raw)
            had_partial = bool(slow.tail)
            begin = time.monotonic()
            drain(begin + stall_seconds / 2, healthy)
            pre_seek_bytes = queued_bytes(slow.sock)
            report["bytesAlreadyQueuedOnSlowPeerBeforeSeek"] = pre_seek_bytes
            seek_start = time.monotonic()
            api("player/seek", "POST", {"positionSeconds": 30})
            seek_response = time.monotonic()
            drain(begin + stall_seconds, healthy)
            resume = time.monotonic()
            report["actualReadStallSeconds"] = resume - begin
            report["bytesQueuedOnSlowPeerAtResume"] = queued_bytes(slow.sock)
            drain(resume + 6, slow, healthy)
            old_prefix = slow.raw[raw_offset:raw_offset + pre_seek_bytes]
            enough_read = len(old_prefix) == pre_seek_bytes
            old_lines = runs_old_prefix(old_prefix, had_partial) if enough_read else None
            prefix_path = output.with_suffix(f".{stall_seconds}s.old-tcp.bin")
            prefix_path.write_bytes(old_prefix)
            report.update(oldPrefixStartsPartial=had_partial, oldPrefixSha256=soak.sha256_file(prefix_path))
            healthy_during = [(ts, value) for ts, value in healthy.records if begin <= ts < resume]
            reaction = next((ts for ts, value in healthy.records if ts >= seek_start and value > 3001), None)
            # A small L0 delta can be masked by the 4 s sync curve. Record the
            # observed response; A05's onset gate needs its own state evidence.
            report.update(oldCompleteLinesDeliveredAfterResume=old_lines,
                          healthyFramesDuringStall=len(healthy_during),
                          healthyObservedChangeFromSeekResponseMs=None if reaction is None else (reaction-seek_response)*1000,
                          healthyFinalL0=healthy.records[-1][1], slowFinalL0=slow.records[-1][1],
                          afterRecovery=targets())
            failures = report["failures"]
            if pre_seek_bytes <= 0 or not enough_read:
                failures.append("old stream provenance not demonstrated")
            if old_lines:
                failures.append("pre-seek TCP lines replayed after the peer resumed reading")
            if len(healthy_during) < stall_seconds * 90 or reaction is None or reaction >= resume:
                failures.append("healthy TCP route did not keep sending and respond during the fault")
            if not (7998 <= report["slowFinalL0"] <= 8001 and 8998 <= report["healthyFinalL0"] <= 9001):
                failures.append("both outputs did not converge to their distinct post-seek plateaus")
        finally:
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                report["failures"].append("server shutdown was not graceful")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    server = args.server.resolve(strict=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"scope": "linux-loopback-real-tcp-receive-stall-and-seek", "schemaVersion": 1,
              "startedAtUtc": datetime.now(timezone.utc).isoformat(),
              "assemblySha256": {asm.name: soak.sha256_file(asm) for asm in sorted(server.parent.glob("MultiFunPlayer.*.dll"))},
              "cases": []}
    for stall in (1, 5):
        result = {"requestedReadStallSeconds": stall, "failures": []}
        report["cases"].append(result)
        try:
            run_case(server, args.dotnet, stall, args.output, result)
        except Exception as error:
            result["failures"].append(f"{type(error).__name__}: {error}")
        result["result"] = "fail" if result["failures"] else "pass"
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    report["result"] = "pass" if all(case["result"] == "pass" for case in report["cases"]) else "fail"
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}", flush=True)
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
