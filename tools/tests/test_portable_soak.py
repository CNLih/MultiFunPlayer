import importlib.util
import socket
import tempfile
import time
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "portable_soak", ROOT / "tools" / "run-portable-soak.py")
if SPEC is None or SPEC.loader is None:
    raise ImportError("run-portable-soak.py could not be loaded")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def report(*, graceful=True, sent=10, dropped=0, failed=0, p95=50):
    return {
        "gracefulStop": graceful,
        "output": {
            "sentFrames": sent,
            "droppedFrames": dropped,
            "coalescedFrames": dropped,
            "failedFrames": failed,
        },
        "revisionIntervalMilliseconds": {"p95": p95},
    }


class PortableSoakTests(unittest.TestCase):
    def test_sha256_file_is_stable_for_assembly_evidence(self):
        with tempfile.NamedTemporaryFile() as stream:
            stream.write(b"portable-soak-evidence")
            stream.flush()
            self.assertEqual(
                "89af3662ff6269f7ba37fe3f7713bafc1a2b26fade409b0d38ec521d1a2aaadb",
                MODULE.sha256_file(Path(stream.name)),
            )

    def test_coalesced_count_prefers_canonical_field_for_samples(self):
        self.assertEqual(4, MODULE.coalesced_frame_count({
            "droppedFrames": 0,
            "coalescedFrames": 4,
        }))
        self.assertEqual(2, MODULE.coalesced_frame_count({"droppedFrames": 2}))

    def test_acceptance_passes_observable_smoke_invariants(self):
        result = MODULE.evaluate_acceptance(
            report(dropped=3), max_revision_interval_ms=100)
        self.assertTrue(result["passed"])
        self.assertEqual([], result["failures"])

    def test_acceptance_rejects_abnormal_stop_and_output_loss(self):
        result = MODULE.evaluate_acceptance(
            report(graceful=False, sent=0, dropped=1, failed=2),
            max_revision_interval_ms=100, max_dropped_frames=0)
        self.assertFalse(result["passed"])
        self.assertEqual(4, len(result["failures"]))
        self.assertTrue(any("coalesced 1 frames" in failure for failure in result["failures"]))

    def test_acceptance_prefers_explicit_coalesced_count(self):
        evidence = report(dropped=0)
        evidence["output"]["coalescedFrames"] = 4
        result = MODULE.evaluate_acceptance(evidence, max_dropped_frames=3)
        self.assertFalse(result["passed"])
        self.assertEqual(4, result["observedCoalescedFrames"])

    def test_acceptance_reports_canonical_budget_and_rejects_conflicting_alias(self):
        result = MODULE.evaluate_acceptance(report(dropped=1), max_coalesced_frames=3)
        self.assertTrue(result["passed"])
        self.assertEqual(3, result["maxCoalescedFrames"])
        self.assertEqual(3, result["maxDroppedFrames"])
        with self.assertRaises(ValueError):
            MODULE.evaluate_acceptance(report(), max_dropped_frames=3,
                                       max_coalesced_frames=4)

    def test_optional_jitter_budget_is_enforced(self):
        result = MODULE.evaluate_acceptance(report(p95=125), max_revision_interval_ms=100)
        self.assertFalse(result["passed"])
        self.assertIn("p95 exceeds", result["failures"][0])

    def test_minimum_playback_duration_is_enforced(self):
        evidence = report()
        evidence["durationSeconds"] = 9.5
        result = MODULE.evaluate_acceptance(evidence, min_duration_seconds=10)
        self.assertFalse(result["passed"])
        self.assertEqual(9.5, result["observedDurationSeconds"])
        self.assertIn("below minimum", result["failures"][0])

    def test_tcp_probe_handles_stream_fragments_and_multiple_frames(self):
        with MODULE.TcpProbe(100) as probe:
            probe.measure_after_ns = 0
            with socket.create_connection(("127.0.0.1", probe.port)) as sender:
                sender.sendall(b"L000")
                sender.sendall(b"00I10\nL09999I10 R05123I10\nL05000 L01234\n")
            deadline = time.monotonic() + 2
            while probe.invalid == 0 and time.monotonic() < deadline:
                time.sleep(0.01)
        result = probe.summary()
        self.assertEqual(2, result["validFrames"])
        self.assertEqual(2, result["distinctL0Values"])
        self.assertEqual(1, result["invalidFrames"])
        self.assertTrue(MODULE.tcp_failures(result, 1, 100, False))

    def test_interval_histogram_counts_only_l0_and_keeps_wire_timing_independent(self):
        with MODULE.TcpProbe(20) as probe:
            probe.measure_after_ns = 10
            probe.measure_until_ns = 200_000_010
            probe.record(b"L02000I50", 9)
            probe.record(b"L02000I10 L13000I50", 10)
            probe.record(b"L02001I11", 50_000_010)
            probe.record(b"L02002", 100_000_010)
            probe.record(b"L02003I9999999999999", 150_000_010)
            probe.record(b"L02004I50", 200_000_010)
        result = probe.summary()
        self.assertEqual({10: 1, 11: 1, 10_001: 1}, result["l0IntervalMillisecondsHistogram"])
        self.assertEqual(1, result["l0WithoutInterval"])
        self.assertEqual(20, result["observedHz"])

    def test_route_readback_requires_exactly_the_expected_binding(self):
        expected = {"sourceId": "internal", "outputIds": ["wire"], "scriptId": "fixture.funscript",
                    "scriptMatchMode": "manual", "loopEnabled": False}
        self.assertTrue(MODULE.route_matches([expected], expected))
        self.assertFalse(MODULE.route_matches([], expected))
        self.assertFalse(MODULE.route_matches([expected, expected], expected))
        self.assertFalse(MODULE.route_matches([{**expected, "scriptMatchMode": "global"}], expected))
        self.assertFalse(MODULE.route_matches([{**expected, "outputIds": ["elsewhere"]}], expected))

    def test_routed_fixture_rejects_the_global_clock_and_duplicate_samples(self):
        fixture = MODULE.script_fixture(10_001, varied=True)
        self.assertGreaterEqual(fixture["actions"][-1]["at"], 10_001)
        self.assertEqual([20, 80, 20], [action["pos"] for action in fixture["actions"][:3]])
        valid = {"validFrames": 1000, "l0Frames": 1000, "l0Transitions": 998, "l0Minimum": 1999, "l0Maximum": 7999}
        self.assertEqual([], MODULE.check_routed_wire(valid))
        for fault in ({"l0Minimum": 500}, {"l0Transitions": 50}, {"l0Frames": 800}):
            self.assertTrue(MODULE.check_routed_wire({**valid, **fault}))


if __name__ == "__main__":
    unittest.main()
