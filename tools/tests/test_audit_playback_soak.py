import hashlib
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

SPEC = importlib.util.spec_from_file_location("audit_soak", Path(__file__).resolve().parents[1] / "audit-playback-soak.py")
AUDIT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(AUDIT)


class SoakAuditTests(unittest.TestCase):
    def test_progress_is_not_a_pass(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            (directory / "run.log").write_text("Soak progress: 60.3s; queued 6034; failed 0\n")
            result = AUDIT.audit(directory)
            self.assertEqual("pending", result["status"])
            self.assertIn("6034", result["lastLogLine"])

    def test_timing_and_frozen_assembly_hashes_are_independent_checks(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            server = directory / "server"
            server.mkdir()
            for name in AUDIT.ASSEMBLIES:
                (server / name).write_text(name)
            hashes = {name: AUDIT.hash_file(server / name) for name in AUDIT.ASSEMBLIES}
            report = {
                "result": "pass", "acceptance": {"passed": True}, "playbackPath": "manual-runtime-route",
                "outputProtocol": "tcp", "updateRateHz": 100, "warmupSeconds": 60, "durationSeconds": 28800,
                "playbackStartedAtUtc": "2026-12-01T13:31:37+00:00", "playbackEndedAtUtc": "2026-12-01T21:32:37+00:00",
                "gracefulStop": True, "finalSampleCaptured": True,
                "output": {"failedFrames": 0, "coalescedFrames": 0, "supersededFrames": 0, "reconnects": 0},
                "routeProof": {"expected": AUDIT.EXPECTED_ROUTE, "startupReadback": [AUDIT.EXPECTED_ROUTE],
                               "finalReadback": [AUDIT.EXPECTED_ROUTE], "successfulChecks": 28801,
                               "globalClockScript": "portable-soak-clock-guard.funscript", "globalGuardValuePercent": 5,
                               "fixtureActions": 14500, "fixtureSha256": "a" * 64},
                "process": {"gracefulStop": True, "peakRssBytes": 100_000_000},
                "tcp": {"validFrames": 2_880_000, "invalidFrames": 0, "connections": 1, "error": None,
                        "distinctL0Values": 1200, "l0Frames": 2_880_000, "l0Transitions": 2_850_000,
                        "l0Minimum": 2000, "l0Maximum": 7999, "observedHz": 100, "intervalAbsDeviationP95Ms": 0.9,
                        "intervalAbsDeviationP99Ms": 2.1, "maxIntervalMs": 25},
                "buildEvidence": {"serverAssemblySha256": hashes["MultiFunPlayer.Server.dll"], "productAssemblySha256": hashes},
            }
            path = directory / "report.json"
            path.write_text(json.dumps(report))
            successful = AUDIT.audit(directory)
            self.assertEqual("pass", successful["status"])
            self.assertAlmostEqual(28799.99, successful["tcpObservedSpanSeconds"])
            self.assertEqual("may include graceful shutdown tail", successful["tcpMeasurementEndPolicy"])
            report["tcp"]["observedHz"] = 100.1
            path.write_text(json.dumps(report))
            shorter = AUDIT.audit(directory)
            self.assertEqual("fail", shorter["status"])
            self.assertIn("TCP receive span did not cover the eight-hour window", shorter["failures"])
            report["tcp"]["observedHz"] = 100
            legacy = report.pop("routeProof")
            path.write_text(json.dumps(report))
            self.assertEqual("fail", AUDIT.audit(directory)["status"])
            report["routeProof"] = legacy
            (server / "MultiFunPlayer.Core.dll").write_text("different")
            report["tcp"]["maxIntervalMs"] = 101
            path.write_text(json.dumps(report))
            result = AUDIT.audit(directory)
            self.assertEqual("fail", result["status"])
            self.assertEqual(2, len(result["failures"]))


    @staticmethod
    def write_inventory(directory, name, paths):
        (directory / name).write_text("".join(
            f"{AUDIT.hash_file(directory / path)}  {path}\n" for path in sorted(paths)), encoding="utf-8")

    def test_strict_wrapped_terminal_and_tamper_cases(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            (directory / "server").mkdir()
            (directory / "server" / "wwwroot").mkdir()
            assemblies = {f"server/{name}" for name in AUDIT.ASSEMBLIES}
            executables = {"runner.py", "audit-tool.py", "run.sh"}
            web_asset = directory / "server/wwwroot/index.html"
            for name in assemblies | executables:
                (directory / name).write_text(name)
            web_asset.write_text("web")
            self.write_inventory(directory, "build-sha256.txt", assemblies | executables)
            self.write_inventory(directory, "all-publish-sha256.txt", assemblies | {"server/wwwroot/index.html"})
            ready = AUDIT.audit_strict(directory)
            self.assertEqual("pending", ready["status"])
            self.assertEqual(5, ready["strictProvenance"]["publishedFiles"])
            web_asset.write_text("unexpected")
            with self.assertRaisesRegex(ValueError, "file hash/type mismatch"):
                AUDIT.audit_strict(directory)
            web_asset.write_text("web")
            extra_file = directory / "server" / "extra.dll"
            extra_file.write_text("unexpected")
            with self.assertRaisesRegex(ValueError, "does not enumerate exactly"):
                AUDIT.audit_strict(directory)
            extra_file.unlink()

            actions = [{"at": t, "pos": (20, 80)[i % 2]}
                       for i, t in enumerate(range(0, 28_872_000, 2000))]
            fixture_hash = hashlib.sha256(json.dumps({"actions": actions}, separators=(",", ":")).encode()).hexdigest()
            samples = [dict.fromkeys(AUDIT.COUNTERS, 0) | {
                "state": "Playing", "elapsedSeconds": i, "positionSeconds": i, "cpuSeconds": i * .02,
                "revision": i * 100 + 4, "sentFrames": i * 100, "rssBytes": 10_000_000,
            } for i in range(28_861)]
            binary = directory / "server/MultiFunPlayer.Server.dll"
            report = {
                "server": str(binary), "schemaVersion": 1, "result": "pass", "playbackPath": "manual-runtime-route",
                "outputProtocol": "tcp", "updateRateHz": 100, "engineTickHz": 100, "warmupSeconds": 60,
                "durationSeconds": 28800, "durationSecondsRequested": 28800, "minDurationSeconds": 28800,
                "pollSeconds": 1, "playbackStartedAtUtc": "2026-12-01T13:31:37+00:00",
                "playbackEndedAtUtc": "2026-12-01T21:32:37+00:00", "gracefulStop": True, "finalSampleCaptured": True,
                "acceptance": {"passed": True, "failures": [], "observedDurationSeconds": 28800, "minDurationSeconds": 28800,
                               "maxCoalescedFrames": 0, "maxDroppedFrames": 0, "observedCoalescedFrames": 0, "observedDroppedFrames": 0},
                "samples": samples, "output": {key: samples[-1][key] for key in (*AUDIT.COUNTERS, "sentFrames")},
                "process": {"gracefulStop": True, "peakRssBytes": 10_000_000, "cpuSeconds": samples[-1]["cpuSeconds"]},
                "routeProof": {"expected": AUDIT.EXPECTED_ROUTE, "startupReadback": [AUDIT.EXPECTED_ROUTE],
                               "finalReadback": [AUDIT.EXPECTED_ROUTE], "successfulChecks": len(samples) + 2,
                               "globalClockScript": "portable-soak-clock-guard.funscript", "globalGuardValuePercent": 5,
                               "fixtureActions": len(actions), "fixtureSha256": fixture_hash},
                "tcp": {"validFrames": 2_880_000, "invalidFrames": 0, "connections": 1, "error": None,
                        "distinctL0Values": 1200, "l0Frames": 2_880_000, "l0Transitions": 2_850_000,
                        "l0Minimum": 2000, "l0Maximum": 7999, "observedHz": 100, "intervalAbsDeviationP95Ms": .9,
                        "intervalAbsDeviationP99Ms": 2.1, "maxIntervalMs": 25, "measurementEndBounded": True,
                        "timestampBasis": "receive-chunk-monotonic", "l0WithoutInterval": 0,
                        "l0IntervalMillisecondsHistogram": {"10": 2_880_000}},
                "buildEvidence": {"serverAssemblySha256": AUDIT.hash_file(binary), "serverAssemblyBytes": binary.stat().st_size,
                                  "productAssemblySha256": {Path(path).name: AUDIT.hash_file(directory / path) for path in assemblies}},
            }
            terminal = directory / "report.json"
            terminal.write_text(json.dumps(report))
            self.assertEqual("pending", AUDIT.audit_strict(directory)["status"])
            exit_status = directory / "exit-status.txt"
            exit_status.write_text("runner=0 audit=0\n")
            auto = directory / "audit.json"
            auto.write_text(json.dumps(AUDIT.audit(directory)))
            self.assertEqual("pass", AUDIT.audit_strict(directory)["status"])
            exit_status.write_text("runner=1 audit=0\n")
            self.assertTrue(any("terminal exit" in f for f in AUDIT.audit_strict(directory)["failures"]))
            exit_status.write_text("runner=0 audit=0\n")
            report["samples"][500]["droppedFrames"] = 1
            report["tcp"]["l0IntervalMillisecondsHistogram"]["10"] -= 1
            terminal.write_text(json.dumps(report))
            failures = AUDIT.audit_strict(directory)["failures"]
            self.assertTrue(any("route/resource samples" in f for f in failures))
            self.assertTrue(any("interval coverage" in f for f in failures))
            self.assertTrue(any("does not bind" in f for f in failures))
