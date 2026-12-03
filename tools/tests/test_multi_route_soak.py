import importlib.util
from pathlib import Path
import tempfile
import unittest


SPEC = importlib.util.spec_from_file_location(
    "multi_route_soak", Path(__file__).resolve().parents[1] / "run-multi-route-soak.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class MultiRouteSoakTests(unittest.TestCase):
    def test_distinct_bands_reject_cross_route_guard_duplicates_and_missing_axis(self):
        wire = {"validFrames": 100, "l0Frames": 100, "l0Minimum": 1000,
                "l0Maximum": 2499, "l0Transitions": 99}
        self.assertEqual([], MODULE.check_bands(wire, MODULE.BANDS[0]))
        for band in MODULE.BANDS[1:]:
            self.assertTrue(MODULE.check_bands(wire, band))
        for override in ({"l0Minimum": 500}, {"l0Transitions": 80}, {"l0Frames": 99}):
            self.assertTrue(MODULE.check_bands(wire | override, MODULE.BANDS[0]))

    def test_route_readback_tolerates_order_but_not_wrong_or_duplicate_routes(self):
        expected = [{"sourceId": f"s{i}", "outputIds": [f"t{i}"], "scriptId": f"script{i}"}
                    for i in range(4)]
        self.assertTrue(MODULE.matches_routes(expected[::-1], expected))
        self.assertFalse(MODULE.matches_routes(expected[:-1], expected))
        self.assertFalse(MODULE.matches_routes(expected[:3] + [expected[0]], expected))
        self.assertFalse(MODULE.matches_routes(expected[:3] + [expected[3] | {"outputIds": ["t0"]}], expected))

    def test_window_includes_start_and_excludes_end(self):
        with MODULE.WindowProbe(100) as probe:
            probe.measure_after_ns = 10
            probe.measurement_window = (10, 20)
            probe.idle_window = (20, 30)
            for timestamp in (9, 10, 19, 20, 29, 30):
                probe.record(b"L01234I10", timestamp)
        self.assertEqual(2, probe.summary()["validFrames"])
        self.assertEqual(10, probe.first)
        self.assertEqual(19, probe.last)
        self.assertEqual(2, probe.idle_lines)

    def test_optional_raw_trace_keeps_unmodified_bytes_and_phase(self):
        with tempfile.TemporaryDirectory() as tmp:
            trace = Path(tmp) / 'line.tsv'
            with MODULE.WindowProbe(100, capture_raw=True) as probe:
                probe.measure_after_ns = 10
                probe.measurement_window = (10, 20)
                probe.idle_window = (30, 40)
                probe.record(b'L01000I10', 11)
                probe.record(b'malformed\tline', 19)
                probe.record(b'outside', 21)
                probe.record(b'L02500I10', 30)
                evidence = probe.write_trace(trace)
            self.assertEqual(3, evidence['records'])
            parts = [row.split('\t', 2) for row in trace.read_text().splitlines()]
            self.assertEqual([('measure', 1, b'L01000I10'), ('measure', 9, b'malformed\tline'),
                              ('stop', 0, b'L02500I10')], [(k,int(t),bytes.fromhex(v)) for k,t,v in parts])
