#!/usr/bin/env python3
"""Audit the frozen Linux 8-hour routed TCP run; never confuse progress with a pass."""

import argparse
import hashlib
import json
import math
import re
from datetime import datetime
from pathlib import Path

DURATION = 8 * 60 * 60
RATE = 100
EXPECTED_ROUTE = {"sourceId": "portable-soak-internal", "outputIds": ["portable-soak-tcp"],
                  "scriptId": "portable-soak-routed.funscript", "scriptMatchMode": "manual", "loopEnabled": False}
ASSEMBLIES = {f"MultiFunPlayer.{part}.dll" for part in ("Application", "Core", "Infrastructure", "Server")}


def hash_file(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def audit(directory):
    path = directory / "report.json"
    if not path.is_file():
        if (directory / "scope-correction.json").is_file():
            return {"status": "fail", "failures": ["legacy process lacks a verified runtime route; not a routed soak"]}
        log = directory / "run.log"
        last_line = None
        if log.is_file():
            with log.open("rb") as stream:
                stream.seek(max(0, log.stat().st_size - 4096))
                last_line = next(iter(reversed(stream.read().decode("utf-8", errors="replace").splitlines())), None)
        return {"status": "pending", "reason": "final report is absent", "lastLogLine": last_line}
    def reject_constant(value):
        raise ValueError(f"invalid non-finite JSON constant: {value}")

    report = json.loads(path.read_text(encoding="utf-8"), parse_constant=reject_constant)
    failures = []

    def check(condition, message):
        if not condition:
            failures.append(message)

    def integer(value, minimum, maximum):
        return type(value) is int and minimum <= value <= maximum

    def number(value, minimum, maximum):
        return finite(value) and minimum <= value <= maximum

    check(report.get("result") == "pass" and report.get("acceptance", {}).get("passed") is True,
          "the runner did not report a pass")
    check(report.get("playbackPath") == "manual-runtime-route" and report.get("outputProtocol") == "tcp"
          and report.get("updateRateHz") == RATE and report.get("warmupSeconds") == 60,
          "expected routed TCP, 100 Hz and 60-second warmup")
    proof = report.get("routeProof") or {}
    check(proof.get("expected") == EXPECTED_ROUTE and all(
        proof.get(key) == [EXPECTED_ROUTE] for key in ("startupReadback", "finalReadback")),
        "verified start/end runtime route readbacks are missing or mismatched")
    check(integer(proof.get("successfulChecks"), 3, DURATION * RATE)
          and proof.get("globalClockScript") == "portable-soak-clock-guard.funscript"
          and proof.get("globalGuardValuePercent") == 5
          and integer(proof.get("fixtureActions"), math.ceil(DURATION / 2), DURATION)
          and isinstance(proof.get("fixtureSha256"), str)
          and re.fullmatch(r"[a-f0-9]{64}", proof["fixtureSha256"]) is not None,
          "missing routed fixture, repeated readbacks, or independent global clock guard")
    duration = report.get("durationSeconds")
    check(number(duration, DURATION, DURATION + 30), "did not measure eight hours")
    try:
        start = datetime.fromisoformat(report["playbackStartedAtUtc"])
        end = datetime.fromisoformat(report["playbackEndedAtUtc"])
        check(abs((end - start).total_seconds() - (duration + 60)) < 5, "wall/monotonic duration discrepancy")
    except (KeyError, TypeError, ValueError):
        failures.append("missing or invalid playback timestamps")

    output = report.get("output", {})
    tcp = report.get("tcp", {})
    process = report.get("process", {})
    check(report.get("finalSampleCaptured") is True and report.get("gracefulStop") is True
          and process.get("gracefulStop") is True, "missing final counters or non-graceful stop")
    check(all(output.get(key) == 0 for key in ("failedFrames", "coalescedFrames", "supersededFrames", "reconnects")),
          "server reported failures, coalescing, stale frames, or reconnects")
    check(tcp.get("connections") == 1 and tcp.get("invalidFrames") == 0 and tcp.get("error") is None,
          "receiver saw a reconnect, malformed frame or error")
    check(integer(tcp.get("validFrames"), math.ceil(DURATION * RATE * 0.99), DURATION * RATE * 2)
          and integer(tcp.get("distinctL0Values"), 2, 100_000_000), "insufficient physical TCP observations")
    l0_count = tcp.get("l0Frames")
    check(integer(l0_count, 2, DURATION * RATE * 2) and l0_count == tcp.get("validFrames")
          and integer(tcp.get("l0Minimum"), 1999, 7999)
          and integer(tcp.get("l0Maximum"), tcp["l0Minimum"] + 1, 8000)
          and integer(tcp.get("l0Transitions"), math.ceil((l0_count - 1) * 0.9), l0_count - 1),
          "wire L0 does not prove the changing routed fixture independently of the global player")
    hz, frame_count = tcp.get("observedHz"), tcp.get("validFrames")
    check(number(hz, 99, 101), "rate outside 100 Hz ±1%")
    # The frozen receiver computes Hz using the number of frame intervals
    # over its first-to-last monotonic receive span. Reconstruct that span
    # and verify the wire itself did not measure a shorter test.
    wire_span = (frame_count - 1) / hz if integer(frame_count, 2, DURATION * RATE * 2) and number(hz, 99, 101) else None
    check(number(wire_span, DURATION - 1, DURATION + 60), "TCP receive span did not cover the eight-hour window")
    wire_end_policy = "bounded by scheduled measurement end" if tcp.get("measurementEndBounded") is True else "may include graceful shutdown tail"
    check(all(number(tcp.get(key), 0, limit) for key, limit in (
        ("intervalAbsDeviationP95Ms", 5), ("intervalAbsDeviationP99Ms", 20), ("maxIntervalMs", 100))),
        "receiver timing outside A06 budgets")
    check(integer(process.get("peakRssBytes"), 1, 512 * 1024 ** 2), "RSS missing or over 512 MiB")

    build = report.get("buildEvidence", {})
    assembly_hashes = build.get("productAssemblySha256", {})
    check(isinstance(assembly_hashes, dict) and ASSEMBLIES <= assembly_hashes.keys(), "missing assembly provenance")
    if isinstance(assembly_hashes, dict):
        for name in sorted(ASSEMBLIES & assembly_hashes.keys()):
            binary = directory / "server" / name
            check(binary.is_file() and hash_file(binary) == assembly_hashes[name], f"assembly mismatch: {name}")
    check(build.get("serverAssemblySha256") == (assembly_hashes.get("MultiFunPlayer.Server.dll")
          if isinstance(assembly_hashes, dict) else None), "report server hash disagrees with assembly list")
    return {"status": "fail" if failures else "pass", "failures": failures, "durationSeconds": duration,
            "tcp": tcp, "output": output, "process": process, "reportSha256": hash_file(path),
            "tcpObservedSpanSeconds": wire_span, "tcpMeasurementEndPolicy": wire_end_policy,
            "scope": "Linux native routed TCP soak; not Windows parity, fnOS, Docker or hardware"}



COUNTERS = ("failedFrames", "droppedFrames", "coalescedFrames", "supersededFrames", "reconnects")


def _manifest(directory, name, expected):
    manifest = directory / name
    if manifest.is_symlink():
        raise ValueError(f"{name} must not be a symlink")
    entries = {}
    for line in manifest.read_text(encoding="utf-8").splitlines():
        match = re.fullmatch(r"([a-f0-9]{64})  (.+)", line)
        if not match or match[2] in entries:
            raise ValueError(f"invalid or duplicate entry in {name}")
        entries[match[2]] = match[1]
    if entries.keys() != expected:
        raise ValueError(f"{name} does not enumerate exactly the expected files")
    for name, sha in entries.items():
        file = directory / name
        if not file.is_file() or file.is_symlink() or hash_file(file) != sha:
            raise ValueError(f"frozen file hash/type mismatch: {name}")
    return hash_file(manifest)


def strict_measurements(report, wire_span):
    """Additional checks on bounded runner summaries, without starting the runner."""
    failures = []
    def check(condition, message):
        if not condition:
            failures.append(message)

    tcp, counters, samples = report["tcp"], report["output"], report["samples"]
    duration = report["durationSeconds"]
    acceptance = report["acceptance"]
    check(report.get("schemaVersion") == 1 and report.get("engineTickHz") == RATE
          and report.get("durationSecondsRequested") == report.get("minDurationSeconds") == DURATION
          and report.get("pollSeconds") == 1 and acceptance.get("failures") == []
          and acceptance.get("minDurationSeconds") == DURATION
          and acceptance.get("observedDurationSeconds") == duration,
          "runner configuration or acceptance summary disagrees with the strict scenario")
    frame_count = tcp["validFrames"]
    histogram = tcp.get("l0IntervalMillisecondsHistogram")
    check(tcp.get("measurementEndBounded") is True and tcp.get("timestampBasis") == "receive-chunk-monotonic"
          and finite(wire_span) and DURATION - 1 <= wire_span <= DURATION
          and tcp.get("l0WithoutInterval") == 0 and isinstance(histogram, dict) and histogram
          and all(re.fullmatch(r"0|[1-9][0-9]{0,4}", key) and int(key) <= 10001 and type(value) is int and value > 0
                  for key, value in histogram.items()) and sum(histogram.values()) == frame_count,
          "bounded TCP span or per-frame TCode interval coverage is not proven")
    check(type(counters.get("sentFrames")) is int and abs(counters["sentFrames"] - frame_count - 60 * RATE) <= RATE
          and all(type(counters.get(key)) is int and counters[key] == 0 for key in COUNTERS)
          and acceptance.get("maxCoalescedFrames") == acceptance.get("maxDroppedFrames") == 0
          and acceptance.get("observedCoalescedFrames") == acceptance.get("observedDroppedFrames") == 0,
          "sent/received closure or zero-drop counters disagree")
    actions = [{"at": t, "pos": 80 if t % 4000 else 20} for t in range(0, (DURATION + 60 + 10) * 1000 + 2000, 2000)]
    fixture_sha = hashlib.sha256(json.dumps({"actions": actions}, separators=(",", ":")).encode()).hexdigest()
    route = report["routeProof"]
    check(route["fixtureActions"] == len(actions) and route["fixtureSha256"] == fixture_sha
          and route["successfulChecks"] == len(samples) + 2, "route fixture hash/count or repeated readbacks disagree")
    check(isinstance(samples, list) and len(samples) >= (DURATION + 60) * .95, "too few route/resource samples")
    if not samples:
        return failures
    previous = None
    peak = 0
    for sample in samples:
        if (sample["state"] != "Playing" or not all(type(sample.get(key)) is int and sample[key] >= 0
                for key in (*COUNTERS, "revision", "sentFrames", "rssBytes"))
                or any(sample[key] != 0 for key in COUNTERS)
                or not all(finite(sample.get(key)) and sample[key] >= 0 for key in
                           ("elapsedSeconds", "positionSeconds", "cpuSeconds"))
                or (previous and (not 0 < sample["elapsedSeconds"] - previous["elapsedSeconds"] <= 5
                    or any(sample[key] < previous[key] for key in
                           ("revision", "sentFrames", "positionSeconds", "cpuSeconds"))))):
            failures.append("invalid, regressed or insufficiently frequent route/resource samples")
            break
        peak = max(peak, sample["rssBytes"])
        previous = sample
    process = report["process"]
    first, last = samples[0], samples[-1]
    check(first["elapsedSeconds"] < 1 and abs(last["elapsedSeconds"] - (duration + 60)) < 1
          and last["positionSeconds"] >= DURATION - 5
          and peak == process["peakRssBytes"] and process["cpuSeconds"] == last["cpuSeconds"]
          and all(counters[key] == last[key] for key in (*COUNTERS, "sentFrames")),
          "sample window, final counters or peak resource observations disagree")
    return failures


def audit_strict(directory):
    result = audit(directory)
    if result["status"] == "fail":
        return result
    server = directory / "server"
    if not server.is_dir() or server.is_symlink():
        raise ValueError("missing frozen server directory")
    published = set()
    for path in server.rglob("*"):
        if path.is_symlink() or not (path.is_file() or path.is_dir()):
            raise ValueError(f"unsupported entry in frozen server directory: {path.relative_to(directory)}")
        if path.is_file():
            published.add(path.relative_to(directory).as_posix())
    build_files = {f"server/{name}" for name in ASSEMBLIES} | {"runner.py", "audit-tool.py", "run.sh"}
    result["strictProvenance"] = {"buildManifestSha256": _manifest(directory, "build-sha256.txt", build_files),
                                  "publishManifestSha256": _manifest(directory, "all-publish-sha256.txt", published),
                                  "publishedFiles": len(published)}
    if result["status"] == "pending":
        if (directory / "exit-status.txt").exists():
            raise ValueError("run recorded an exit but final report is missing")
        return result
    report = json.loads((directory / "report.json").read_text(encoding="utf-8"))
    result["failures"].extend(strict_measurements(report, result["tcpObservedSpanSeconds"]))
    binary = server / "MultiFunPlayer.Server.dll"
    if not Path(report["server"]).is_absolute() or Path(report["server"]).resolve() != binary.resolve():
        result["failures"].append("runner report is not bound to this named freeze")
    if report["buildEvidence"]["serverAssemblyBytes"] != binary.stat().st_size:
        result["failures"].append("reported server assembly size differs")
    exit_path = directory / "exit-status.txt"
    if not exit_path.exists():
        # The wrapper writes this after it has published its own audit.
        if result["failures"]:
            result["status"] = "fail"
        else:
            result.update(status="pending", reason="runner report exists but wrapper terminal marker is absent")
        return result
    if exit_path.read_text(encoding="utf-8").split() != ["runner=0", "audit=0"]:
        result["failures"].append("wrapper reports nonzero or malformed terminal exit")
    automatic_path = directory / "audit.json"
    automatic = json.loads(automatic_path.read_text(encoding="utf-8"))
    if (automatic.get("status") != "pass" or automatic.get("reportSha256") != result["reportSha256"]
            or automatic.get("durationSeconds") != result["durationSeconds"]):
        result["failures"].append("wrapper audit does not bind to the terminal report")
    result["strictProvenance"]["wrapperAuditSha256"] = hash_file(automatic_path)
    result["strictProvenance"]["wrapperExitSha256"] = hash_file(exit_path)
    result["status"] = "fail" if result["failures"] else "pass"
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run_directory", type=Path)
    parser.add_argument("--strict", action="store_true", help="require full freeze manifests, bounded samples and terminal wrapper proof")
    args = parser.parse_args()
    try:
        report = (audit_strict if args.strict else audit)(args.run_directory)
    except (OSError, AttributeError, ValueError, TypeError, OverflowError, KeyError, IndexError) as error:
        report = {"status": "fail", "failures": [str(error)]}
    print(json.dumps(report, indent=2, allow_nan=False))
    return {"pass": 0, "fail": 1, "pending": 2}[report["status"]]


if __name__ == "__main__":
    raise SystemExit(main())
