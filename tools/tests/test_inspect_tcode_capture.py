import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

SPEC = importlib.util.spec_from_file_location(
    "tcode_capture", Path(__file__).resolve().parents[1] / "inspect-tcode-capture.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class CaptureAuditTests(unittest.TestCase):
    def audit(self, rows):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "commands.jsonl"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            return MODULE.audit(path, "L0", 1_000_000)

    @staticmethod
    def row(sample, received, command):
        return {"connection_id": 1, "sample_index": sample, "receive_us": received, "command": command}

    def test_separates_discontinuities_and_counts_axis_commands(self):
        report = self.audit([self.row(0, 100, "L05000I0 R05000I0"),
                             self.row(1, 2_000_000, "L06321I15"),
                             self.row(2, 2_015_000, "L04567I15")])
        self.assertEqual({"L0": 3, "R0": 1}, report["axisCommandCounts"])
        self.assertEqual([1, 2], [segment["frames"] for segment in report["segments"]])
        self.assertEqual({0: 1, 15: 2}, report["reportedIntervalMsCounts"])

    def test_rejects_lost_samples_and_duplicate_axis(self):
        for rows in ([self.row(0, 100, "L00000"), self.row(2, 200, "L09999")],
                     [self.row(0, 100, "L00000 L09999")]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                self.audit(rows)
