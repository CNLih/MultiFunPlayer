import csv
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).resolve().parents[1] / "compare-playback-frames.py"
FIELDS = ("case_id", "sample_index", "route_id", "axis", "monotonic_us", "media_position_ms",
          "raw_script_value", "final_value", "state", "sync_active", "auto_home_active", "speed_limited")
ROW = ("case", 0, "route-a", "L0", 10000, 10, 0.2, 0.3, "playing", "false", "false", "false")


class FrameComparisonTests(unittest.TestCase):
    def run_comparison(self, reference, candidate):
        with tempfile.TemporaryDirectory() as directory:
            paths = [Path(directory) / name for name in ("reference.csv", "candidate.csv")]
            for path, rows in zip(paths, (reference, candidate)):
                if rows is not None:
                    with path.open("w", newline="", encoding="utf-8") as result:
                        writer = csv.writer(result)
                        writer.writerow(FIELDS)
                        writer.writerows(rows)
            result = subprocess.run([sys.executable, str(TOOL), "--reference", str(paths[0]),
                                     "--candidate", str(paths[1])], capture_output=True, check=False)
            return result.returncode, json.loads(result.stdout)

    def test_two_routes_may_share_case_sample_and_axis(self):
        second = (*ROW[:2], "route-b", *ROW[3:])
        self.assertEqual(0, self.run_comparison([ROW, second], [second, ROW])[0])

    def test_shifted_time_state_and_value_are_not_hidden(self):
        changed = (*ROW[:4], 12000, 10, 0.25, "", "paused", *ROW[9:])
        code, report = self.run_comparison([ROW], [changed])
        self.assertEqual(1, code)
        self.assertEqual(4, report["failureCount"])

    def test_duplicate_non_finite_and_empty_fail(self):
        non_finite = (*ROW[:7], "nan", *ROW[8:])
        for candidate in ([ROW, ROW], [non_finite], []):
            with self.subTest(candidate=candidate):
                self.assertEqual(1, self.run_comparison([ROW], candidate)[0])

    def test_missing_oracle_blocks(self):
        self.assertEqual(2, self.run_comparison(None, [ROW])[0])
