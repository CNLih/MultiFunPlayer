import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location('frozen_io', Path(__file__).resolve().parents[1] / 'audit-frozen-io.py')
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class FrozenIoAuditTests(unittest.TestCase):
    def test_duplicate_axis_and_malformed_fields_are_rejected(self):
        self.assertEqual({'L0': 2000, 'R2': 6999}, AUDIT.decode('L02000I10 R26999I10'))
        with self.assertRaisesRegex(ValueError, 'duplicate'):
            AUDIT.decode('L02000 L02001')
        with self.assertRaisesRegex(ValueError, 'malformed'):
            AUDIT.decode('L02000 R2garbage')

    def test_raw_axis_change_fails_even_with_fresh_hash_and_green_summary(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / 'raw-axes-linux.wire.jsonl'
            cases = {name: dict(mismatches=0, result='pass', expectedPercent=percent, frames=10)
                     for name, percent in AUDIT.AXES.items()}
            cases['priority-link-overrides-local-track']['priorityApiReadback'] = True
            cases['reject-axis-link-cycle'] = {'result':'pass','rejected':True,'readback':{'L1':'L2','L2':None}}
            samples = [{'case': case, 'line': ' '.join(f'{axis}{round(9999*p/100):04d}' for axis, p in v.items())}
                       for case,v in AUDIT.AXES.items() for _ in range(10)]

            def report():
                path.write_text(''.join(json.dumps(row) + '\n' for row in samples))
                return dict(wireSha256=AUDIT.sha(path), fnosProfile=False, gracefulShutdown=True, cases=cases)

            self.assertEqual(110, AUDIT.axes(Path(root), 'linux', report(), {})['rawFramesCompared'])
            samples[0]['line'] = 'L02000'  # Drops the originally required R2.
            with self.assertRaisesRegex(ValueError, 'raw axes differ'):
                AUDIT.axes(Path(root), 'linux', report(), {})
