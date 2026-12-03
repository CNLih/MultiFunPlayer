#!/usr/bin/env python3
"""Capture and compare the image actually running on Linux Docker and fnOS.

Only read-only, allowlisted Docker inspect fields are collected. A match covers
image identity on one architecture, not FPK lifecycle, playback, or proof that
an operator's Docker daemon is hosted on physical fnOS hardware.
"""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import subprocess


DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
PIN = re.compile(r"(?:[a-z0-9]+(?:[.-][a-z0-9]+)*(?::[0-9]+)?/)?"
                 r"[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*@sha256:[0-9a-f]{64}")
HEX = re.compile(r"[0-9a-f]{64}")
CAPTURE_KIND = "docker-running-image-observation"
CONTAINER_FIELDS = (".Id", ".Image", ".Config.Image", ".State.Running", ".State.StartedAt",
                    ".RestartCount", ".State.Paused", ".State.Restarting")
# Select only MFP_PLATFORM, never print the other environment variables.
PLATFORM_TEMPLATE = ('{{range .Config.Env}}{{if ge (len .) 13}}'
                     '{{if eq (slice . 0 13) "MFP_PLATFORM="}}{{json (slice . 13)}}{{println}}{{end}}{{end}}{{end}}')


def fields(docker, command, selectors, fields_to_read, tail=None):
    template = "\n".join("{{json " + item + "}}" for item in fields_to_read)
    if tail is not None:
        template += "\n" + tail
    try:
        completed = subprocess.run([docker, *command, "--format", template, *selectors],
                                   check=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                   encoding="utf-8", timeout=15)
    except (OSError, subprocess.SubprocessError) as error:
        # Do not emit daemon errors, whose messages can contain local endpoints.
        raise ValueError(f"Docker {' '.join(command)} failed: {type(error).__name__}") from error
    return [json.loads(line) for line in completed.stdout.splitlines() if line]


def normalize_arch(value):
    return {"x86_64": "amd64", "amd64": "amd64", "aarch64": "arm64", "arm64": "arm64"}.get(value)


def valid_time(text):
    if not isinstance(text, str):
        raise ValueError("missing timestamp")
    stamp = datetime.fromisoformat(text.replace("Z", "+00:00"))
    if stamp.tzinfo is None or stamp.year < 2000:
        raise ValueError("missing timezone or non-runtime timestamp")
    return stamp


def validate(record, platform, release):
    if not isinstance(record, dict):
        return ["observation is not an object"]
    errors = []
    def require(predicate, reason):
        if not predicate:
            errors.append(reason)

    def match(key, pattern):
        value = record.get(key)
        return isinstance(value, str) and bool(pattern.fullmatch(value))

    require(type(record.get("schemaVersion")) is int and record["schemaVersion"] == 1
            and record.get("kind") == CAPTURE_KIND, "unrecognized observation schema")
    require(record.get("platform") == platform, "platform role mismatch")
    require(record.get("platformMarker") == ("fnos" if platform == "fnos" else None), "MFP_PLATFORM marker mismatch")
    require(record.get("releaseReference") == record.get("containerImageReference") == release,
            "container was not created with the exact expected release digest")
    require(match("containerId", HEX) and match("daemonIdSha256", HEX), "missing container or Docker daemon identity")
    require(match("runningImageId", DIGEST) and record.get("resolvedReleaseImageId") == record.get("runningImageId"),
            "the locally resolved release digest does not identify the running image")
    require(record.get("running") is True and record.get("stableDuringCapture") is True,
            "container was not running stably during inspection")
    require(record.get("dockerOs") == record.get("imageOs") == "linux", "not a Linux runtime/image")
    require(record.get("imageArchitecture") in ("amd64", "arm64")
            and record.get("imageArchitecture") == record.get("dockerArchitecture"),
            "image does not match the Docker daemon architecture")
    try:
        require(valid_time(record.get("containerStartedAt")) <= valid_time(record.get("observedAtUtc")),
                "container started after observation")
    except ValueError:
        errors.append("invalid observation or container start timestamp")
    return errors


def observe(docker, container, platform, release):
    def container_snapshot():
        snapshot = fields(docker, ("container", "inspect"), ("--", container), CONTAINER_FIELDS, PLATFORM_TEMPLATE)
        if len(snapshot) not in (8, 9):
            raise ValueError("ambiguous container snapshot or duplicate platform markers")
        return snapshot

    first = container_snapshot()
    daemon_id, docker_os, docker_arch = fields(docker, ("info",), (), (".ID", ".OSType", ".Architecture"))
    if not isinstance(daemon_id, str) or not daemon_id.strip():
        raise ValueError("Docker Engine did not report an identity")
    image_id, image_os, image_arch = fields(docker, ("image", "inspect"), ("--", release),
                                            (".Id", ".Os", ".Architecture"))
    # Refuse observations made across a restart, container recreation, or pause.
    second = container_snapshot()
    record = {
        "schemaVersion": 1, "kind": CAPTURE_KIND, "observedAtUtc": datetime.now(timezone.utc).isoformat(),
        "platform": platform, "platformMarker": first[8] if len(first) == 9 else None,
        "releaseReference": release, "containerImageReference": first[2],
        "containerId": first[0], "runningImageId": first[1], "resolvedReleaseImageId": image_id,
        "running": first[3] is True and first[6] is False and first[7] is False,
        "containerStartedAt": first[4], "stableDuringCapture": first == second,
        "daemonIdSha256": hashlib.sha256(daemon_id.encode()).hexdigest(),
        "dockerOs": docker_os, "dockerArchitecture": normalize_arch(docker_arch),
        "imageOs": image_os, "imageArchitecture": normalize_arch(image_arch),
    }
    errors = validate(record, platform, release)
    if errors:
        raise ValueError("; ".join(errors))
    return record


def compare(linux, fnos, release):
    errors = [f"{platform}: {err}" for platform, record in (("linux", linux), ("fnos", fnos))
              for err in validate(record, platform, release)]
    if not errors:
        if (linux["daemonIdSha256"] == fnos["daemonIdSha256"] or linux["containerId"] == fnos["containerId"]):
            errors.append("observations do not identify distinct Docker daemons and containers")
        if linux["imageArchitecture"] != fnos["imageArchitecture"]:
            errors.append("different architectures cannot establish identical running image bits")
        if linux["runningImageId"] != fnos["runningImageId"]:
            errors.append("Docker image configuration IDs differ despite the claimed release pin")
    return {
        "result": "fail" if errors else "pass", "scope": "same-architecture-running-image-identity-only",
        "releaseReference": release, "architecture": linux["imageArchitecture"] if not errors else None,
        "runningImageId": linux["runningImageId"] if not errors else None,
        "requiresOperatorHostProvenance": True, "errors": errors,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subs = parser.add_subparsers(dest="command", required=True)
    capture = subs.add_parser("capture")
    capture.add_argument("--docker", default="docker")
    capture.add_argument("--container", required=True)
    capture.add_argument("--platform", choices=("linux", "fnos"), required=True)
    audit = subs.add_parser("compare")
    audit.add_argument("--linux", required=True, type=Path)
    audit.add_argument("--fnos", required=True, type=Path)
    for command in (capture, audit):
        command.add_argument("--expected-image", required=True)
        command.add_argument("--output", type=Path)
    args = parser.parse_args()
    if not PIN.fullmatch(args.expected_image):
        parser.error("--expected-image must be a repository@sha256:<64 lowercase hex> reference without a tag")
    if args.command == "capture" and (not args.container or args.container.startswith("-")):
        parser.error("--container must be a Docker name or ID")
    try:
        if args.command == "capture":
            result = observe(args.docker, args.container, args.platform, args.expected_image)
        else:
            result = compare(json.loads(args.linux.read_text(encoding="utf-8")),
                             json.loads(args.fnos.read_text(encoding="utf-8")), args.expected_image)
    except (OSError, ValueError) as error:
        result = {"result": "fail", "errors": [str(error)]}
    text = json.dumps(result, indent=2, sort_keys=True) + "\n"
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(text, encoding="utf-8")
    else:
        print(text, end="")
    return 1 if result.get("result") == "fail" else 0


if __name__ == "__main__":
    raise SystemExit(main())
