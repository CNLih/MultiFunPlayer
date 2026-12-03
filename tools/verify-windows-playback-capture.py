#!/usr/bin/env python3
"""Bind a returned Windows WPF capture to a known DLL, fixture and frozen Linux replay."""
from __future__ import annotations

import argparse
import csv
from itertools import zip_longest
import hashlib
import importlib.util
import json
import math
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tempfile
import zipfile


IDENTITY = re.compile(r"[a-zA-Z0-9_-]{1,64}")
AXIS = re.compile(r"[A-Z][0-9]")
FILES = ("manifest.json", "frames.csv", "timeline.jsonl")
BUNDLE_LIMITS = {"reference/manifest.json": 64 * 1024, "reference/frames.csv": 64 * 1024**2,
                 "reference/timeline.jsonl": 64 * 1024**2, "fixture.funscript": 16 * 1024**2,
                 "sanitized-settings.json": 64 * 1024, "receipt.json": 64 * 1024}
ASSEMBLIES = {"applicationAssemblySha256": "MultiFunPlayer.Application.dll",
              "coreAssemblySha256": "MultiFunPlayer.Core.dll"}
SPEC = importlib.util.spec_from_file_location("compare_playback_frames", Path(__file__).with_name("compare-playback-frames.py"))
compare = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(compare)


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read_object(path):
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(value, dict):
        raise ValueError(f"expected a JSON object in {path.name}")
    return value


def validate_reference(folder, known_desktop_hash):
    reference = read_object(folder / "manifest.json")
    if (type(reference.get("schemaVersion")) is not int or reference["schemaVersion"] != 1
            or reference.get("kind") != "desktop-wpf-live-tap" or reference.get("completed") is not True
            or type(reference.get("droppedSamples")) is not int or reference["droppedSamples"] != 0
            or type(reference.get("samples")) is not int or reference["samples"] <= 0):
        raise ValueError("reference manifest is invalid, partial, or reports dropped samples")
    if reference.get("desktopAssemblySha256") != known_desktop_hash:
        raise ValueError("reference assembly does not match the known Windows baseline")
    for key, pattern in (("caseId", IDENTITY), ("routeId", IDENTITY), ("axis", AXIS)):
        value = reference.get(key)
        if not isinstance(value, str) or not pattern.fullmatch(value):
            raise ValueError(f"invalid reference {key}")
    for name, key in (("frames.csv", "framesSha256"), ("timeline.jsonl", "timelineSha256")):
        if digest(folder / name) != reference.get(key):
            raise ValueError(f"{name} hash differs from the reference manifest")
    count, previous_time = 0, -1
    with (folder / "frames.csv").open(newline="", encoding="utf-8-sig") as frames, \
            (folder / "timeline.jsonl").open(encoding="utf-8-sig") as timeline:
        reader = csv.DictReader(frames)
        columns = reader.fieldnames or []
        if set(columns) != compare.REQUIRED or len(columns) != len(compare.REQUIRED):
            raise ValueError("unexpected reference CSV columns")
        for row, line in zip_longest(reader, timeline):
            if row is None or line is None or None in row or any(value is None for value in row.values()):
                raise ValueError(f"missing timeline sample or malformed CSV row {count}")
            sample = json.loads(line)
            if not isinstance(sample, dict):
                raise ValueError(f"invalid timeline sample {count}")
            clock, media, rate, playing = (sample.get(field) for field in
                                           ("monotonicUs", "mediaPositionMs", "playbackSpeed", "playing"))
            if (type(sample.get("sampleIndex")) is not int or sample["sampleIndex"] != count
                    or type(clock) is not int or clock < 0 or clock < previous_time or (count == 0 and clock != 0)
                    or type(media) not in (int, float) or not math.isfinite(media) or media < 0
                    or type(rate) not in (int, float) or not 0.25 <= rate <= 4 or type(playing) is not bool
                    or row["case_id"] != reference["caseId"] or row["route_id"] != reference["routeId"]
                    or row["axis"] != reference["axis"] or int(row["sample_index"]) != count
                    or int(row["monotonic_us"]) != clock or float(row["media_position_ms"]) != media
                    or row["state"] != ("playing" if playing else "paused")):
                raise ValueError(f"reference frame identity or clock differs at sample {count}")
            previous_time = clock
            count += 1
    if count != reference["samples"]:
        raise ValueError("reference frame/timeline count differs from the manifest")
    return reference


def settings_request(settings, reference):
    if set(settings) != {"singleAxis", "axes", "sync"}:
        raise ValueError("settings must contain only singleAxis, axes and sync")
    if (not isinstance(settings["axes"], list) or not settings["axes"] or not isinstance(settings["sync"], dict)
            or not isinstance(settings["singleAxis"], str) or not AXIS.fullmatch(settings["singleAxis"])):
        raise ValueError("supply explicit axis and playback synchronization settings")
    if any(not isinstance(axis, dict) for axis in settings["axes"]):
        raise ValueError("invalid replay axis configuration")
    relevant = [axis for axis in settings["axes"] if axis.get("axis") == reference["axis"]]
    if (len(relevant) != 1 or type(relevant[0].get("minimum")) not in (int, float) or relevant[0]["minimum"] != 0
            or type(relevant[0].get("maximum")) not in (int, float) or relevant[0]["maximum"] != 1
            or relevant[0].get("inverted", False) is not False or relevant[0].get("limitEnabled", False) is not False):
        raise ValueError("pre-mapping desktop axis requires range [0,1], no output inversion and no output clamp")
    return {"schemaVersion": 1, "caseId": reference["caseId"], "routeId": reference["routeId"],
            "compareAxes": [reference["axis"]], "timeline": "reference/timeline.jsonl",
            "referenceManifest": "reference/manifest.json", "script": "fixture.funscript", **settings}


def validate_candidate(folder, input_root, frozen, samples):
    candidate = read_object(folder / "manifest.json")
    expected = {"schemaVersion": 1, "kind": "portable-candidate", "samples": samples, "rows": samples,
                "requestSha256": digest(input_root / "request.json"),
                "scriptSha256": digest(input_root / "fixture.funscript"),
                "timelineSha256": digest(input_root / "reference/timeline.jsonl"),
                "referenceManifestSha256": digest(input_root / "reference/manifest.json"),
                "framesSha256": digest(folder / "frames.csv"), **frozen}
    for field, value in expected.items():
        if type(candidate.get(field)) is not type(value) or candidate[field] != value:
            raise ValueError(f"candidate manifest field {field} does not bind to verified inputs/outputs")
    return candidate


def run(args, result):
    if unavailable := [name for name in FILES if not (args.reference / name).is_file()]:
        result.update(status="blocked", reason="Windows capture missing: " + ", ".join(unavailable))
        return
    frozen = {key: digest(args.frozen_server / name) for key, name in ASSEMBLIES.items()}
    for key, name in ASSEMBLIES.items():
        if digest(args.replay.resolve().parent / name) != frozen[key]:
            raise ValueError(f"PlaybackReplay is linked to a different {name}; rebuild before comparing")
    result["expectedFrozenReplayDependencies"] = frozen
    result["replayAssemblySha256"] = digest(args.replay)
    baseline_hash, script_hash = digest(args.known_desktop_dll), digest(args.known_script)
    inputs = args.output / "inputs"
    reference_root = inputs / "reference"
    reference_root.mkdir(parents=True)
    for name in FILES:
        shutil.copyfile(args.reference / name, reference_root / name)
    shutil.copyfile(args.captured_script, inputs / "fixture.funscript")
    shutil.copyfile(args.settings, inputs / "sanitized-settings.json")
    if digest(inputs / "fixture.funscript") != script_hash:
        raise ValueError("returned script differs from the independently known fixture")
    reference = validate_reference(reference_root, baseline_hash)
    result["inputSha256"] = {
        "desktopAssembly": baseline_hash, "script": script_hash,
        "referenceManifest": digest(reference_root / "manifest.json"),
        "referenceFrames": reference["framesSha256"], "timeline": reference["timelineSha256"],
        "sanitizedSettings": digest(inputs / "sanitized-settings.json"),
    }
    request = settings_request(read_object(inputs / "sanitized-settings.json"), reference)
    request_path = inputs / "request.json"
    request_path.write_text(json.dumps(request, ensure_ascii=True, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    candidate = args.output / "candidate"
    with (args.output / "replay.log").open("wb") as log:
        replay = subprocess.run([args.dotnet, str(args.replay.resolve()), str(request_path.resolve()),
                                 str(candidate.resolve())], stdout=log, stderr=subprocess.STDOUT, timeout=300)
    if replay.returncode:
        raise ValueError(f"PlaybackReplay failed (code {replay.returncode}); see replay.log")
    result["candidate"] = validate_candidate(candidate, inputs, frozen, reference["samples"])
    # Same replayed timeline: compare capture and candidate clock fields exactly.
    verdict = compare.compare(reference_root / "frames.csv", candidate / "frames.csv", 1e-6, 0, 0)
    result.update(status=verdict["status"], comparedAxis=reference["axis"], comparison=verdict)



def unpack_bundle(path, destination):
    """Read a fixed return envelope; never extract arbitrary ZIP paths."""
    if path.stat().st_size > sum(BUNDLE_LIMITS.values()):
        raise ValueError("Windows return ZIP exceeds the audit budget")
    with zipfile.ZipFile(path) as archive:
        members = {}
        seen = set()
        for info in archive.infolist():
            name = info.filename
            mode = (info.external_attr >> 16) & 0o170000
            if info.orig_filename != name or name in seen:
                raise ValueError("ambiguous or duplicate Windows return ZIP member")
            seen.add(name)
            if name == "reference/" and info.is_dir() and mode in (0, stat.S_IFDIR) and info.file_size == 0:
                continue
            if (name not in BUNDLE_LIMITS or info.is_dir() or mode not in (0, stat.S_IFREG)
                    or info.file_size > BUNDLE_LIMITS.get(name, 0) or info.flag_bits & 1
                    or info.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)):
                raise ValueError("unexpected, unsafe, oversized or encrypted Windows return ZIP member")
            members[name] = info
        if members.keys() != BUNDLE_LIMITS.keys():
            raise ValueError("incomplete Windows return ZIP")
        checksums = {}
        for name, info in members.items():
            target = destination / name
            target.parent.mkdir(parents=True, exist_ok=True)
            size = 0
            with archive.open(info) as source, target.open("xb") as sink:
                while chunk := source.read(1024 * 1024):
                    size += len(chunk)
                    if size > info.file_size:
                        raise ValueError("ZIP member expanded beyond declared size")
                    sink.write(chunk)
            if size != info.file_size:
                raise ValueError("wrong ZIP member size")
            if name != "receipt.json":
                checksums[name] = digest(target)
    receipt = read_object(destination / "receipt.json")
    if (set(receipt) != {"schemaVersion", "kind", "files"} or type(receipt["schemaVersion"]) is not int
            or receipt["schemaVersion"] != 1 or receipt["kind"] != "windows-capture-return"
            or receipt["files"] != checksums):
        raise ValueError("receipt does not match returned files")
    return checksums


def run_bundle(args, result):
    if not args.bundle.is_file():
        result.update(status="blocked", reason="Windows return ZIP is missing")
        return
    with tempfile.TemporaryDirectory(prefix="mfp-win-return-") as temp:
        root = Path(temp)
        checksums = unpack_bundle(args.bundle, root)
        result["returnBundle"] = {"sha256": digest(args.bundle), "verifiedContents": checksums,
                                  "scope": "transport integrity only; operator must attest to actual Windows capture and settings"}
        args.reference = root / "reference"
        args.captured_script = root / "fixture.funscript"
        args.settings = root / "sanitized-settings.json"
        run(args, result)

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("known-desktop-dll", "known-script", "frozen-server", "replay", "output"):
        parser.add_argument("--" + name, type=Path, required=True)
    for name in ("reference", "captured-script", "settings", "bundle"):
        parser.add_argument("--" + name, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    loose = [args.reference, args.captured_script, args.settings]
    if (args.bundle and any(loose)) or (not args.bundle and not all(loose)):
        parser.error("use --bundle, or specify --reference, --captured-script and --settings together")
    try:
        args.output.mkdir(parents=True)
    except OSError as error:
        parser.error(f"output directory must be new: {error}")
    report = {"schemaVersion": 1, "scope": "single-axis-WPF-capture-vs-frozen-portable-replay",
              "operatorCaptureAndSettingsProvenanceRequired": True}
    try:
        (run_bundle if args.bundle else run)(args, report)
    except (ValueError, OSError, OverflowError, RuntimeError, csv.Error, zipfile.BadZipFile, subprocess.SubprocessError) as error:
        report.update(status="fail", reason=str(error))
    text = json.dumps(report, indent=2, sort_keys=True, allow_nan=False) + "\n"
    (args.output / "verification.json").write_text(text, encoding="utf-8")
    print(f"{report['status']}: {args.output / 'verification.json'}")
    return {"pass": 0, "fail": 1, "blocked": 2}[report["status"]]


if __name__ == "__main__":
    raise SystemExit(main())
