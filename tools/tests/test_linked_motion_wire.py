import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('motion_wire',
    Path(__file__).resolve().parents[1] / 'check-linked-motion-wire.py')
MOTION = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MOTION)


class MotionWireTests(unittest.TestCase):
    def windows(self):
        return {'rising': [{'L0': 4000 + i, 'R0': 3000 + i} for i in range(100)],
                'flat': [{'L0': 5999, 'R0': 5000} for _ in range(100)],
                'falling': [{'L0': 5999 - i, 'R0': 5000 + i} for i in range(100)]}

    def test_plateau_and_later_resume_must_both_be_observable(self):
        windows = self.windows()
        self.assertEqual(MOTION.summarize(windows)['flat']['rotationSpread'], 0)
        windows['flat'][0]['R0'] += 1
        with self.assertRaisesRegex(ValueError, 'plateau'):
            MOTION.summarize(windows)
        windows = self.windows()
        for row in windows['falling']:
            row['R0'] = 5000
        with self.assertRaisesRegex(ValueError, 'did not visibly move'):
            MOTION.summarize(windows)
