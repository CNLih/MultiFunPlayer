import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('live_funscript', Path(__file__).resolve().parents[1] / 'check-live-funscript.py')
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class LiveFunscriptTests(unittest.TestCase):
    def test_envelope_checks_every_turning_point_not_only_endpoints(self):
        times, points = (100, 110, 120), (0, 100, 0)
        low, high = MODULE.envelope(times, points, 105, 115)
        self.assertAlmostEqual(50*99.99-2, low)
        self.assertAlmostEqual(100*99.99+2, high)
        self.assertEqual(50, MODULE.linear(times, points, 105))
