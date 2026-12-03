import importlib.util
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location('frozen_output_modes', Path(__file__).resolve().parents[1] / 'audit-frozen-output-modes.py')
MODE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODE)


class FrozenOutputModeAuditTests(unittest.TestCase):
    def test_tcode_range_and_midpoint(self):
        self.assertEqual('5000', MODE.digits(50))
        self.assertEqual('2600', MODE.digits(10, 20, 80))
        self.assertEqual('7399', MODE.digits(90, 20, 80))

    def test_missing_duration_and_fixed_field_are_checked_independently(self):
        with tempfile.TemporaryDirectory() as root:
            report_path = Path(root) / 'polled.json'
            raw = report_path.with_suffix('.fixed.tcode')
            raw.write_bytes(b'L05000\n' * 100)
            windows = {
                'unbound': ([], []), 'global': ([], []), 'missing-first-duration': ([], []),
                'reconnect-no-history': ([], []), 'first-segment': (['L07399I500'], ['L08999I500']),
                'next-segment': (['L02600I250'], ['L01000I250']), 'reassign-boundary': ([], ['L01000I250']),
                'removed-and-new-owner': ([], ['L05000I500']),
            }
            def diag(sent, reconnect):
                return dict(updateType='PolledUpdate',sentFrames=sent,reconnects=reconnect,failedFrames=0,coalescedFrames=0)

            report = dict(profile='linux',gracefulShutdown=True,fixedWireSha256=MODE.sha(raw),fixedWireFrames=100,
                          diagnostics={'a':diag(2,1),'b':diag(4,0),'fixed':{'updateType':'FixedUpdate'}},
                          windows={k:dict(a=a,b=b,fixed=['L05000']*100 if k=='next-segment' else []) for k,(a,b) in windows.items()})
            self.assertEqual(6, MODE.polled(report, report_path, False)['polledCommands'])
            report['windows']['missing-first-duration']['a'].append('L02000I1')
            with self.assertRaisesRegex(ValueError, 'absence of duration'):
                MODE.polled(report, report_path, False)
            report['windows']['missing-first-duration']['a'].clear()
            raw.write_bytes(b'L05000I10\n' * 100)
            report['fixedWireSha256'] = MODE.sha(raw)
            with self.assertRaisesRegex(ValueError, 'not completely untimed'):
                MODE.polled(report, report_path, False)
