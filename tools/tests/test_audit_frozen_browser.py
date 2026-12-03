import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('browser_audit', Path(__file__).resolve().parents[1] / 'audit-frozen-browser.py')
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class FrozenBrowserAuditTests(unittest.TestCase):
    def test_gap_or_wrong_trajectory_does_not_pass_a_green_summary(self):
        raw = []
        for t in range(0, 6000, 10):
            position = 20 + .015*t if t < 4000 else 140 - .015*t
            raw.append((t, int(position * 99.99 + .5)))
        report = dict(windowStartMs=0, windowEndMs=6000, seconds=6, frames=600, observedHz=100,
                      maxGapMs=10, maxFixtureDeviationTCodeUnits=0)
        self.assertEqual(600, AUDIT.raw_window(raw, report)['frames'])
        with self.assertRaisesRegex(ValueError, 'raw TCP'):
            AUDIT.raw_window(raw[:301]+[(3010, 12)]+raw[302:], report)
        with self.assertRaisesRegex(ValueError, 'incomplete'):
            AUDIT.raw_window(raw[:300]+raw[320:], report)

    def test_duplicate_axis_is_rejected(self):
        self.assertEqual(2000, AUDIT.l0('L02000I10 R06999I10'))
        for text in ('L02000 L02000', 'L02000 R0junk', 'R06999'):
            with self.assertRaises(ValueError):
                AUDIT.l0(text)
