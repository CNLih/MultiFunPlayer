#!/usr/bin/env python3
"""Audit a desktop TCP capture without claiming media-time or algorithm alignment."""

import argparse
import hashlib
import json
import re
from collections import Counter
from pathlib import Path

TOKEN = re.compile(r"([A-Z][0-9])([0-9]{3,8})(?:I([0-9]+))?\Z")


def audit(path: Path, axis: str, gap_us: int) -> dict:
    digest = hashlib.sha256()
    counts: Counter[str] = Counter()
    intervals: Counter[int] = Counter()
    segments = []
    frames = 0
    previous = None
    values: set[str] = set()
    segment = None
    with path.open("rb") as source:
        for number, line in enumerate(source, 1):
            digest.update(line)
            try:
                if not line.endswith(b"\n"):
                    raise ValueError("incomplete record")
                row = json.loads(line)
                key = (row.get("connection_id", 1), row["sample_index"], row["receive_us"])
                if any(type(part) is not int or part < 0 for part in key):
                    raise ValueError("invalid connection, sample, or timestamp")
                connection, index, received = key
                if previous is None or connection != previous[0]:
                    if index != 0 or (previous is not None and connection <= previous[0]):
                        raise ValueError("connection records are missing or reordered")
                    segment = None
                elif index != previous[1] + 1 or received < previous[2]:
                    raise ValueError("sample sequence is missing, duplicated or reordered")
                elif received - previous[2] > gap_us:
                    segment = None
                previous = key
                if segment is None:
                    segment = {"connectionId": connection, "firstSample": index,
                               "firstReceiveUs": received, "frames": 0, "axisCommands": 0}
                    segments.append(segment)
                tokens = row["command"].split()
                seen = set()
                if not tokens:
                    raise ValueError("empty command")
                for token in tokens:
                    match = TOKEN.fullmatch(token)
                    if not match or match[1] in seen:
                        raise ValueError(f"invalid or duplicate axis token: {token!r}")
                    seen.add(match[1])
                    counts[match[1]] += 1
                    if match[1] == axis:
                        values.add(match[2])
                        if match[3] is not None:
                            intervals[int(match[3])] += 1
                        segment["axisCommands"] += 1
                segment["frames"] += 1
                segment["lastSample"] = index
                segment["durationUs"] = received - segment["firstReceiveUs"]
                frames += 1
            except (AttributeError, KeyError, TypeError, ValueError) as error:
                raise ValueError(f"record {number}: {error}") from error
    if frames == 0 or counts[axis] == 0:
        raise ValueError(f"no commands for {axis}")
    return {"status": "valid-capture", "sha256": digest.hexdigest(), "frames": frames,
            "axis": axis, "axisCommandCounts": dict(counts), "distinctAxisValues": len(values),
            "reportedIntervalMsCounts": dict(sorted(intervals.items())), "gapUs": gap_us,
            "segments": segments, "alignment": "receive-time-only; no Windows media position"}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("capture", type=Path)
    parser.add_argument("--axis", default="L0")
    parser.add_argument("--gap-us", type=int, default=1_000_000)
    parser.add_argument("--script", type=Path, help="optional input fixture to identify by hash")
    args = parser.parse_args()
    if args.gap_us <= 0:
        parser.error("--gap-us must be positive")
    try:
        report = audit(args.capture, args.axis.upper(), args.gap_us)
        if args.script:
            raw = args.script.read_bytes()
            actions = json.loads(raw.decode("utf-8-sig"))["actions"]
            report["input"] = {"sha256": hashlib.sha256(raw).hexdigest(), "actions": len(actions),
                               "firstActionMs": min(action["at"] for action in actions),
                               "lastActionMs": max(action["at"] for action in actions)}
    except (KeyError, OSError, TypeError, ValueError) as error:
        print(json.dumps({"status": "fail", "reason": str(error)}))
        return 1
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
