import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location('navigation_parity',
    Path(__file__).resolve().parents[1] / 'check-script-navigation-parity.py')
NAV = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(NAV)


class NavigationReferenceTests(unittest.TestCase):
    def test_next_includes_exact_threshold_but_previous_excludes_it(self):
        points = [('a', .85), ('书签', 2.75), ('c', 4.25)]
        self.assertEqual(NAV.expected_seek(points, 'SeekToNext', 1.25, None), [2.75])
        self.assertEqual(NAV.expected_seek(points, 'SeekToPrev', 4.25, None), [.85])
        self.assertEqual(NAV.expected_seek(points, 'SeekToByName', 0, 'A'), [.85])
        self.assertEqual(NAV.expected_seek(points, 'SeekToByName', 0, '书签'), [2.75])
        self.assertEqual(NAV.expected_seek(points, 'SeekToByIndex', 0, -1), [])

    def test_extracted_blocks_keep_exact_body_and_require_both_anchors(self):
        text = 'prefix\n    Start()\n    body();\n    End()'
        self.assertEqual(NAV.block(text, '    Start()', '    End()'), '    Start()\n    body();\n')
        with self.assertRaises(ValueError):
            NAV.block(text, '    Start()', '    Missing()')

    def test_candidate_must_match_cycle_tick_and_all_rows(self):
        with tempfile.TemporaryDirectory() as tmp:
            reference, candidate = Path(tmp) / 'reference', Path(tmp) / 'candidate'
            loop = {'kind': 'loop-cycle', 'tick': 77, 'seek': 1.1}
            reference.write_text(json.dumps({'kind': 'metadata'}) + '\n' + json.dumps(loop) + '\n')
            candidate.write_text(json.dumps(loop) + '\n')
            self.assertEqual(NAV.audit_segment_candidate(reference, candidate)['exactCycleMatches'], 1)
            candidate.write_text(json.dumps(dict(loop, tick=78)) + '\n')
            with self.assertRaisesRegex(ValueError, 'mismatch at row 0'):
                NAV.audit_segment_candidate(reference, candidate)
            candidate.write_text('')
            with self.assertRaisesRegex(ValueError, 'expected 1 portable segment rows'):
                NAV.audit_segment_candidate(reference, candidate)
