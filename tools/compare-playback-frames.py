#!/usr/bin/env python3
"""Compare playback-parity frames.csv files from the desktop oracle and portable candidate.

This tool does not generate either side. A missing reference file is a blocked
comparison, not a pass.
"""

from __future__ import annotations

import argparse
import csv
import json
import sys
from pathlib import Path


def load(path: Path) -> dict[tuple[str, str, str], dict[str, str]]:
    rows: dict[tuple[str, str, str], dict[str, str]] = {}
    with path.open(newline="", encoding="utf-8") as handle:
        for row in csv.DictReader(handle):
            key = (row["case_id"], row["sample_index"], row["axis"])
            rows[key] = row
    return rows


def compare(reference: Path, candidate: Path, tolerance: float) -> dict[str, object]:
    left = load(reference)
    right = load(candidate)
    missing = sorted(set(left) - set(right))
    unexpected = sorted(set(right) - set(left))
    failures = []
    for key in sorted(set(left) & set(right)):
        raw_left = left[key].get("final_value", "")
        raw_right = right[key].get("final_value", "")
        if raw_left == "" or raw_right == "":
            if raw_left != raw_right:
                failures.append({"key": key, "reason": "missing-value-mismatch"})
            continue
        delta = abs(float(raw_left) - float(raw_right))
        if delta > tolerance:
            failures.append({"key": key, "delta": delta})
    return {
        "status": "pass" if not missing and not unexpected and not failures else "fail",
        "tolerance": tolerance,
        "compared": len(set(left) & set(right)),
        "missing": missing[:20],
        "unexpected": unexpected[:20],
        "failures": failures[:20],
        "failureCount": len(failures) + len(missing) + len(unexpected),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--reference", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--tolerance", type=float, default=1e-6)
    args = parser.parse_args()
    if not args.reference.is_file() or not args.candidate.is_file():
        json.dump({"status": "blocked", "reason": "reference or candidate frames.csv is missing"}, sys.stdout)
        print()
        return 2
    report = compare(args.reference, args.candidate, args.tolerance)
    json.dump(report, sys.stdout, indent=2)
    print()
    return 0 if report["status"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
