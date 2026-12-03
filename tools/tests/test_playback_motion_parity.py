import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location('motion_parity',
    Path(__file__).resolve().parents[1] / 'check-playback-motion-parity.py')
MOTION = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MOTION)


class MotionParityTests(unittest.TestCase):
    def test_source_block_anchors_ignore_substrings_and_preserve_the_body(self):
        text = 'prefix\n   void Begin()\n   {\n       Print("void End()");\n   }\n   void End()\n'
        self.assertEqual(MOTION.source_block(text, '   void Begin()', '   void End()'),
                         '   void Begin()\n   {\n       Print("void End()");\n   }\n')

    def test_motion_audit_distinguishes_missing_values_and_requires_complete_ticks(self):
        row = {'fixture': 'test', 'motion': 'Random', 'axis': 'R0', 'tick': 0, 'delta': .01,
               'playing': True, 'referenceProviderUpdates': 1, 'referenceSyncRequests': 0,
               'reference': None, 'candidate': 0, 'referenceRaw': None, 'candidateRaw': None,
               'referenceInside': False, 'candidateInside': False, 'referenceSync': False,
               'candidateSync': False, 'referenceLinkedHome': False, 'candidateLinkedHome': False}
        with tempfile.TemporaryDirectory() as name, patch.object(MOTION, 'TICKS', 1), patch.object(MOTION, 'SCENARIOS', 1):
            path = Path(name) / 'trace.jsonl'
            path.write_text(json.dumps(row) + '\n')
            self.assertEqual(MOTION.audit(path, require_extended=False)['result'], 'fail')
            row['candidate'] = None
            path.write_text(json.dumps(row) + '\n')
            self.assertEqual(MOTION.audit(path, require_extended=False)['result'], 'pass')
            path.write_text(path.read_text() * 2)
            with self.assertRaisesRegex(ValueError, 'duplicated'):
                MOTION.audit(path, require_extended=False)
