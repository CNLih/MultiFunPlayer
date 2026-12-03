#!/usr/bin/env python3
"""Compare desktop oracle and portable candidate frames without shifting time."""

from __future__ import annotations

import argparse
import csv
import json
import math
import sys
from pathlib import Path

KEY = ("case_id", "sample_index", "route_id", "axis")
STATE = ("state", "sync_active", "auto_home_active", "speed_limited")
NUMERIC = ("monotonic_us", "media_position_ms", "raw_script_value", "final_value")
REQUIRED = set((*KEY, *STATE, *NUMERIC))
OPTIONAL_VALUES = {"raw_script_value", "final_value"}


def load(path: Path) -> dict[tuple[str, int, str, str], dict[str, str | float | None]]:
    rows = {}
    with path.open(newline="", encoding="utf-8-sig") as handle:
        reader = csv.DictReader(handle)
        headers = reader.fieldnames or []
        if len(headers) != len(set(headers)) or REQUIRED - set(headers):
            raise ValueError(f"{path}: duplicate or missing columns: {sorted(REQUIRED - set(headers))}")
        for row in reader:
            try:
                if None in row or any(row[name] is None for name in REQUIRED):
                    raise ValueError("incorrect field count")
                case_id, index, route_id, axis = (row[name].strip() for name in KEY)
                key = (case_id, int(index), route_id, axis)
                if not case_id or not route_id or not axis or key[1] < 0:
                    raise ValueError("invalid frame identity")
                if key in rows:
                    raise ValueError(f"duplicate frame identity {key}")
                values: dict[str, str | float | None] = {}
                for name in NUMERIC:
                    raw = row[name].strip()
                    value = None if not raw and name in OPTIONAL_VALUES else float(raw)
                    if value is not None and (not math.isfinite(value) or (name == "monotonic_us" and value < 0)):
                        raise ValueError(f"invalid {name}: {raw!r}")
                    values[name] = value
                for name in STATE:
                    value = row[name].strip().casefold()
                    if not value or (name != "state" and value not in ("true", "false")):
                        raise ValueError(f"invalid state field {name}: {value!r}")
                    values[name] = value
                rows[key] = values
            except (TypeError, ValueError) as error:
                raise ValueError(f"{path}:{reader.line_num}: {error}") from error
    if not rows:
        raise ValueError(f"{path}: no frame data")
    return rows


def compare(reference: Path, candidate: Path, tolerance: float,
            time_tolerance_us: float = 1000, media_tolerance_ms: float = 1) -> dict[str, object]:
    left, right = load(reference), load(candidate)
    missing, unexpected = sorted(left.keys() - right.keys()), sorted(right.keys() - left.keys())
    failures = []
    failure_count = len(missing) + len(unexpected)
    limits = {"monotonic_us": time_tolerance_us, "media_position_ms": media_tolerance_ms,
              "raw_script_value": tolerance, "final_value": tolerance}
    maxima = dict.fromkeys(NUMERIC, 0.0)
    common = left.keys() & right.keys()
    for key in sorted(common):
        for field in (*NUMERIC, *STATE):
            a, b = left[key][field], right[key][field]
            if isinstance(a, float) and isinstance(b, float):
                delta = abs(a - b)
                maxima[field] = max(maxima[field], delta)
                if delta <= limits[field]:
                    continue
            elif a == b:
                continue
            failure_count += 1
            if len(failures) < 20:
                failures.append({"key": key, "field": field, "reference": a, "candidate": b})
    return {
        "status": "pass" if not failure_count else "fail",
        "tolerance": tolerance,
        "limits": limits,
        "maxAbsoluteError": {field: delta if math.isfinite(delta) else None for field, delta in maxima.items()},
        "compared": len(common),
        "missing": missing[:20],
        "unexpected": unexpected[:20],
        "failures": failures,
        "failureCount": failure_count,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--tolerance", type=float, default=1e-6)
    parser.add_argument("--time-tolerance-us", type=float, default=1000)
    parser.add_argument("--media-tolerance-ms", type=float, default=1)
    args = parser.parse_args()
    limits = (args.tolerance, args.time_tolerance_us, args.media_tolerance_ms)
    if any(not math.isfinite(x) or x < 0 for x in limits):
        parser.error("tolerances must be finite and non-negative")
    if not args.reference.is_file() or not args.candidate.is_file():
        report = {"status": "blocked", "reason": "reference or candidate frames.csv is missing"}
        exit_code = 2
    else:
        try:
            report = compare(args.reference, args.candidate, *limits)
            exit_code = 0 if report["status"] == "pass" else 1
        except (ValueError, OSError, csv.Error) as error:
            report = {"status": "fail", "reason": str(error)}
            exit_code = 1
    json.dump(report, sys.stdout, indent=2, allow_nan=False)
    print()
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
