import importlib.util
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location('multi_route_audit',
    Path(__file__).resolve().parents[1] / 'audit-multi-route-soak.py')
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class MultiRouteAuditTests(unittest.TestCase):
    def wire(self):
        return {'validFrames': 60000, 'l0Frames': 60000, 'invalidFrames': 0, 'connections': 1,
                'error': None, 'timestampBasis': 'receive-chunk-monotonic', 'l0Minimum': 1200,
                'l0Maximum': 2300, 'distinctL0Values': 200, 'l0Transitions': 59999,
                'l0IntervalMillisecondsHistogram': {'10': 60000}, 'l0WithoutInterval': 0,
                'observedHz': 100., 'intervalAbsDeviationP95Ms': 1., 'intervalAbsDeviationP99Ms': 2.,
                'maxIntervalMs': 15.}

    def test_wrong_route_and_partial_histogram_fail_even_with_normal_rate(self):
        valid = self.wire()
        self.assertEqual(AUDIT.wire_metrics(valid, (10, 25))['frames'], 60000)
        with self.assertRaisesRegex(ValueError, 'band'):
            AUDIT.wire_metrics(valid, (30, 45))
        with self.assertRaisesRegex(ValueError, 'fields'):
            AUDIT.wire_metrics(valid | {'l0IntervalMillisecondsHistogram': {'10': 59999}}, (10, 25))

    def test_recompute_raw_timestamps_exact_bytes_and_idle_window(self):
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / 'wire.tsv'
            def line(window, t, data):
                return f'{window}\t{t}\t{data.hex()}\n'
            valid = ''.join((line('measure', 0, b'L01000I10'), line('measure', 10_000_000, b'L01003I10'),
                             line('measure', 22_000_000, b'L01005I12')))
            f.write_text(valid + line('stop', 0, b'L01006I10'))
            summary = AUDIT.raw_tcp(f)
            self.assertEqual(3, summary['validFrames'])
            self.assertEqual(2., summary['intervalAbsDeviationP95Ms'])
            self.assertEqual(1, summary['settledStopLines'])
            self.assertEqual({'10': 2, '12': 1}, summary['l0IntervalMillisecondsHistogram'])
            f.write_text(valid + line('measure', 600_000_000_000, b'L01000I10'))
            with self.assertRaisesRegex(ValueError, 'out-of-window'):
                AUDIT.raw_tcp(f)
            f.write_text(valid + line('measure', 23_000_000, b'L01000I10 L01003I10'))
            with self.assertRaisesRegex(ValueError, 'malformed TCode'):
                AUDIT.raw_tcp(f)

    def test_missing_report_is_not_pass_and_terminal_without_report_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            self.assertEqual(AUDIT.audit(path, path)['status'], 'pending')
            (path / 'exit-status.txt').write_text('1\n')
            self.assertEqual(AUDIT.audit(path, path)['status'], 'fail')
