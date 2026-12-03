import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location('frozen_oracles',
    Path(__file__).resolve().parents[1] / 'audit-frozen-playback-oracles.py')
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class FrozenOracleAuditTests(unittest.TestCase):
    def test_missing_value_is_not_zero_and_non_finite_is_invalid(self):
        self.assertEqual(AUDIT.maximum_error(None, None), 0)
        self.assertEqual(AUDIT.maximum_error(None, 0), float('inf'))
        self.assertEqual(AUDIT.maximum_error(float('nan'), 0), float('inf'))

    def test_fixed_encoder_rejects_changed_and_missing_rows(self):
        rows = [{'precision': digits, 'legacy': 'L0000\n', 'linux': 'L0000\n'}
                for digits in (3, 4) for _ in range(264)]
        self.assertEqual(AUDIT.inspect_rows('encoder', rows)['rows'], 528)
        with self.assertRaisesRegex(ValueError, 'coverage'):
            AUDIT.inspect_rows('encoder', rows[:-1])
        rows[1]['linux'] = 'L0000'
        with self.assertRaisesRegex(ValueError, 'bytes mismatch'):
            AUDIT.inspect_rows('encoder', rows)

    def test_state_flags_are_checked_independently_of_position(self):
        with self.assertRaisesRegex(ValueError, 'state or bytes mismatch'):
            AUDIT.inspect_rows('home', [{'reference': 0, 'candidate': 0, 'referenceRaw': None,
                'candidateRaw': None, 'referenceSync': False, 'candidateSync': False,
                'referenceHome': True, 'candidateHome': False}])
