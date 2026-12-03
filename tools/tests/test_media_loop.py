import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('media_loop', Path(__file__).resolve().parents[1] / 'check-media-loop.py')
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class MediaLoopTests(unittest.TestCase):
    def test_requires_complete_periods_and_respects_origin_and_target(self):
        events = [{'receivedAt': .53*i, 'requestedSeconds': 0, 'clipPositionSeconds': 1.06} for i in range(101)]
        self.assertEqual('pass', MODULE.analyze_loop(events,1.4,2,100)['result'])
        self.assertEqual('fail', MODULE.analyze_loop(events[:-1],1.4,2,100)['result'])
        events[50]['requestedSeconds'] = .01
        self.assertEqual('fail', MODULE.analyze_loop(events,1.4,2,100)['result'])
        events[50]['requestedSeconds'] = 0
        events[50]['clipPositionSeconds'] = .1
        self.assertEqual('fail', MODULE.analyze_loop(events,1.4,2,100)['result'])
