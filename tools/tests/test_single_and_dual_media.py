import importlib.util
from pathlib import Path
import unittest


SPEC = importlib.util.spec_from_file_location(
    "single_dual_media", Path(__file__).resolve().parents[1] / "compare-single-and-dual-media.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class SingleDualMediaTests(unittest.TestCase):
    def test_declared_anchor_allows_sampling_phase_but_not_edited_values(self):
        single = [(i / 100, i) for i in range(300)]
        dual = [(i / 100 + .004, i) for i in range(300)]
        self.assertTrue(MODULE.compare_series(single, dual)["passed"])
        dual[100] = (dual[100][0], 0)
        result = MODULE.compare_series(single, dual)
        self.assertFalse(result["passed"])
        self.assertEqual(1, result["outsideTolerance"])
        self.assertFalse(MODULE.compare_series(single[:50], dual)["passed"])

    def test_lost_samples_are_not_hidden_by_looking_up_more_distant_neighbors(self):
        dual = [(i / 100, i) for i in range(300)]
        single = dual[:100] + dual[105:]
        self.assertFalse(MODULE.compare_series(single, dual)["passed"])
