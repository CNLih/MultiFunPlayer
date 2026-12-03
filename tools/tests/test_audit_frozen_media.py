import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('frozen_media', Path(__file__).resolve().parents[1] / 'audit-frozen-media.py')
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class FrozenMediaAuditTests(unittest.TestCase):
    def test_loop_with_missing_frames_fails_even_if_clocks_are_periodic(self):
        boundaries = list(range(100))
        wire = [i / 10 for i in range(1000)]
        self.assertEqual(([1, 1], 10), AUDIT.periods(boundaries, wire, .75, 1.25))
        with self.assertRaisesRegex(ValueError, 'empty loop cycle'):
            AUDIT.periods(boundaries, [t for t in wire if not 20 <= t < 21], .75, 1.25)

    def test_time_and_axis_must_both_match(self):
        self.assertEqual([0, 1], AUDIT.timeline([(0, 2399), (1, 7601)], 2399, 7601))
        for rows in ([(0, 2398)], [(2, 4000), (1, 4000)]):
            with self.assertRaisesRegex(ValueError, 'trace time or L0 range'):
                AUDIT.timeline(rows, 2399, 7601)
