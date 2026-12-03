import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location(
    "independent_media_routes", Path(__file__).resolve().parents[1] / "check-independent-media-routes.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class IndependentMediaRoutesTests(unittest.TestCase):
    def test_seek_changes_only_one_clock_and_preserves_earlier_oracle(self):
        with patch.object(MODULE.time, 'monotonic', return_value=10):
            a = MODULE.MediaFixture('a', 3, 1.25)
            b = MODULE.MediaFixture('b', 18, .5)
        with patch.object(MODULE.time, 'monotonic', return_value=14):
            a.seek(45)
        self.assertEqual(5.5, a.position(12))
        self.assertEqual(46.25, a.position(15))
        self.assertEqual(20.5, b.position(15))
        self.assertEqual([], b.controls)
        self.assertEqual([45], a.controls)
        self.assertNotEqual(a.expected(15), b.expected(15))

    def test_wire_verification_rejects_wrong_oracle_and_duplicate_publish_rate(self):
        stamp = [x / 100 for x in range(300)]
        wire = [(at, round(at * 50)) for at in stamp]
        golden = lambda at: round(at * 50)
        self.assertTrue(MODULE.verify_wire(wire, golden, 0, 3)['passed'])
        self.assertFalse(MODULE.verify_wire(wire, lambda at: golden(at) + MODULE.TOLERANCE + 1, 0, 3)['passed'])
        duplicate = [point for sample in wire for point in (sample, sample)]
        self.assertFalse(MODULE.verify_wire(duplicate, golden, 0, 3)['passed'])
        self.assertFalse(MODULE.verify_wire([], golden, 0, 3)['passed'])
