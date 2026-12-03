import importlib.util
from pathlib import Path
import unittest


SPEC = importlib.util.spec_from_file_location(
    "routed_seek_latency", Path(__file__).resolve().parents[1] / "check-routed-seek-latency.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class RoutedSeekLatencyTests(unittest.TestCase):
    def test_only_directional_change_after_request_and_inside_trial_counts(self):
        rows = [(0.9, 2999), (1, 2001), (1.01, 1990), (1.02, 2002), (1.03, 3000)]
        self.assertEqual((1.02, 2002), MODULE.detect_onset(rows, 1, 1.03, 2000, 8000))
        self.assertEqual((1.01, 1990), MODULE.detect_onset(rows, 1, 1.03, 2000, 1000))
        self.assertIsNone(MODULE.detect_onset(rows, 1, 1.02, 2000, 8000))

    def test_p95_uses_nearest_rank_without_interpolation(self):
        self.assertEqual(29, MODULE.nearest_rank(list(reversed(range(1, 31))), .95))
        self.assertIsNone(MODULE.nearest_rank([], .95))
        self.assertEqual(40, MODULE.LIMIT_MS)
