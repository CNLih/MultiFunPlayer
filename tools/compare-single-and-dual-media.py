#!/usr/bin/env python3
"""Compare live single-target and concurrently routed TCP traces at known fixture anchors."""
import argparse
from bisect import bisect_left
import hashlib
import json
import math
from pathlib import Path

TIME_LIMIT = .012  # one nominal tick plus 2 ms receive scheduling tolerance
AXIS_LIMIT = 3  # includes at most one tick of sampling phase, not an A01 threshold
SOURCES = {"a": ("a-main", "a-copy"), "b": ("b-main",)}


def read_report(path, role):
    report = json.loads(path.read_text(encoding="utf-8"))
    if report["result"] != "pass" or report["onlySource"] != role or report["targetRateHz"] != 100:
        raise ValueError(f"unexpected build scope or unsuccessful trace: {path.name}")
    expected = ({role: [f"{role}-main"]} if role else {key: list(targets) for key, targets in SOURCES.items()})
    bindings = {row["sourceId"]: sorted(row["outputIds"]) for row in report["initialRoutes"]}
    if bindings != {key: sorted(values) for key, values in expected.items()} or report["initialRoutes"] != report["finalRoutes"]:
        raise ValueError(f"incorrect route topology or failed route readback: {path.name}")
    wire = path.with_suffix(".wire.jsonl").read_bytes()
    if hashlib.sha256(wire).hexdigest() != report["wireSha256"]:
        raise ValueError(f"wire hash mismatch: {path.name}")
    rows = [json.loads(line) for line in wire.splitlines()]
    return report, rows


def samples(bundle, source, target, phase):
    report, rows = bundle
    anchor = report["sources"][source]["anchors"][int(phase != "before-seeks")][0]
    window = report["measurementWindows"][phase]
    series = [(r["elapsedSeconds"] - anchor, r["l0"]) for r in rows
              if r["target"] == target and window["from"] <= r["elapsedSeconds"] < window["until"]]
    if not series or series != sorted(series, key=lambda point: point[0]):
        raise ValueError(f"missing or unsorted receive trace: {target} {phase}")
    return series


def compare_series(single, dual):
    start, stop = max(single[0][0], dual[0][0]), min(single[-1][0], dual[-1][0])
    times = [row[0] for row in single]
    selected = [(t, value) for t, value in dual if start <= t <= stop]
    maximum_time = maximum_axis = bad = 0
    for stamp, value in selected:
        slot = bisect_left(times, stamp)
        neighbors = single[max(slot-1, 0):min(slot+1, len(single))]
        at, other = min(neighbors, key=lambda item: abs(item[0] - stamp))
        dt, dy = abs(at-stamp), abs(other-value)
        maximum_time, maximum_axis = max(maximum_time, dt), max(maximum_axis, dy)
        bad += (dt > TIME_LIMIT or dy > AXIS_LIMIT)
    return {"pairedSamples": len(selected), "overlapSeconds": max(0, stop-start), "maxTimeDifferenceMs": maximum_time*1000,
            "maxTCodeUnitDifference": maximum_axis, "outsideTolerance": bad,
            "passed": stop-start >= 2.5 and len(selected) >= math.floor((stop-start)*98) and bad == 0}


def audit(a, b, dual):
    singles = {key: read_report(path, key) for key, path in (("a", a), ("b", b))}
    together = read_report(dual, None)
    report = together[0]
    windows = {}
    for key, ref in singles.items():
        if (ref[0]["assemblySha256"] != report["assemblySha256"]
                or ref[0]["harnessSha256"] != report["harnessSha256"]):
            raise ValueError("single and dual runs used different assemblies or test harness")
        left, right = ref[0]["sources"][key], report["sources"][key]
        if (left["speed"], [p[1] for p in left["anchors"]], left["seekPositions"]) != (
                right["speed"], [p[1] for p in right["anchors"]], right["seekPositions"]):
            raise ValueError(f"control input/anchored media trajectory mismatch for source {key}")
        for target in SOURCES[key]:
            windows[target] = {phase: compare_series(samples(ref, key, f"{key}-main", phase),
                                                     samples(together, key, target, phase))
                               for phase in ("before-seeks", f"after-{key}-seek")}
    return {"result": "pass" if all(row["passed"] for target in windows.values() for row in target.values()) else "fail",
            "windows": windows, "assemblySha256": report["assemblySha256"], "timeLimitMs": TIME_LIMIT*1000,
            "tcodeUnitLimit": AXIS_LIMIT, "alignment": "fixture initial position or recorded server-side seek; no fitted shift"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("a", "b", "dual", "output"):
        parser.add_argument("--"+name, type=Path, required=True)
    args = parser.parse_args()
    try:
        result = audit(args.a, args.b, args.dual)
    except (OSError, ValueError, KeyError, IndexError, TypeError) as error:
        result = {"result": "error", "error": str(error)}
    args.output.write_text(json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(f"{result['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[result["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
