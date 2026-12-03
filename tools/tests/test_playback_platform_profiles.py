import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location('profile_probe',
    Path(__file__).resolve().parents[1] / 'check-playback-platform-profiles.py')
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


class PrecisionFixtureTests(unittest.TestCase):
    def test_one_digit_still_distinguishes_all_source_positions(self):
        self.assertEqual(probe.expected_commands(1), ['L02I10', 'L04I10', 'L05I10', 'L07I10'])
        self.assertEqual(probe.expected_commands(None), probe.expected_commands(4))

    def test_expected_width_and_order(self):
        for digits in range(1, 9):
            results = probe.expected_commands(digits)
            self.assertEqual(4, len(set(results)))
            self.assertTrue(all(len(value) == digits + 5 for value in results))
            self.assertEqual(sorted(results), results)
