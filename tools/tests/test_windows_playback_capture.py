import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
import warnings
import zipfile
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location(
    "verify_windows_playback_capture", Path(__file__).resolve().parents[1] / "verify-windows-playback-capture.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class WindowsPlaybackCaptureTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.root = Path(root.name)
        self.frames = self.root / "frames.csv"
        self.frames.write_text(
            "case_id,sample_index,monotonic_us,media_position_ms,route_id,axis,raw_script_value,final_value,state,sync_active,auto_home_active,speed_limited\n"
            "test,0,0,3,internal,L0,0.2,0.2,paused,false,false,false\n", encoding="utf-8")
        self.timeline = self.root / "timeline.jsonl"
        self.timeline.write_text('{"sampleIndex":0,"monotonicUs":0,"mediaPositionMs":3,"playing":false,"playbackSpeed":1}\n')
        self.expected_hash = "1" * 64
        self.manifest = {"schemaVersion": 1, "kind": "desktop-wpf-live-tap", "completed": True, "droppedSamples": 0,
                         "samples": 1, "caseId": "test", "routeId": "internal", "axis": "L0",
                         "desktopAssemblySha256": self.expected_hash}
        self.seal()

    def seal(self):
        self.manifest.update(framesSha256=MODULE.digest(self.frames), timelineSha256=MODULE.digest(self.timeline))
        (self.root / "manifest.json").write_text(json.dumps(self.manifest))

    def test_valid_reference_requires_known_windows_binary(self):
        self.assertEqual(self.manifest, MODULE.validate_reference(self.root, self.expected_hash))
        with self.assertRaisesRegex(ValueError, "known Windows baseline"):
            MODULE.validate_reference(self.root, "0" * 64)

    def test_tamper_and_self_consistent_hash_with_mismatched_clock_are_distinct_failures(self):
        self.timeline.write_text(self.timeline.read_text().replace('"mediaPositionMs":3', '"mediaPositionMs":4'))
        with self.assertRaisesRegex(ValueError, "hash differs"):
            MODULE.validate_reference(self.root, self.expected_hash)
        self.seal()
        with self.assertRaisesRegex(ValueError, "clock differs at sample 0"):
            MODULE.validate_reference(self.root, self.expected_hash)

    def test_refuses_count_mismatch_and_incomplete_run(self):
        self.manifest['samples'] = 2
        self.seal()
        with self.assertRaisesRegex(ValueError, "count differs"):
            MODULE.validate_reference(self.root, self.expected_hash)
        self.manifest['completed'] = False
        self.seal()
        with self.assertRaisesRegex(ValueError, "partial"):
            MODULE.validate_reference(self.root, self.expected_hash)

    def test_pre_mapping_settings_disallow_transforming_candidate_output(self):
        axis = {"axis": "L0", "minimum": 0, "maximum": 1}
        settings = {"singleAxis": "L0", "axes": [axis], "sync": {"durationSeconds": 0}}
        request = MODULE.settings_request(settings, self.manifest)
        self.assertEqual(["L0"], request["compareAxes"])
        self.assertEqual("reference/manifest.json", request["referenceManifest"])
        for override in ({"minimum": 0.25}, {"limitEnabled": True}, {"inverted": True}):
            with self.assertRaisesRegex(ValueError, "pre-mapping"):
                MODULE.settings_request(settings | {"axes": [axis | override]}, self.manifest)

    def test_missing_capture_blocks_without_starting_candidate(self):
        self.timeline.unlink()
        report = {}
        with patch.object(MODULE.subprocess, "run") as run:
            MODULE.run(SimpleNamespace(reference=self.root), report)
        self.assertEqual("blocked", report["status"])
        run.assert_not_called()

    def test_stale_local_replay_dependencies_fail_before_execution(self):
        frozen, replay = self.root / "server", self.root / "replay"
        frozen.mkdir()
        replay.mkdir()
        for name in MODULE.ASSEMBLIES.values():
            (frozen / name).write_bytes(b"frozen")
            (replay / name).write_bytes(b"stale")
        args = SimpleNamespace(reference=self.root, frozen_server=frozen, replay=replay / "PlaybackReplay.dll")
        with patch.object(MODULE.subprocess, "run") as run:
            with self.assertRaisesRegex(ValueError, "rebuild before comparing"):
                MODULE.run(args, {})
        run.assert_not_called()


    def zip_return(self, extra=None, tamper=False):
        files = {"reference/"+name: (self.root/name).read_bytes() for name in MODULE.FILES}
        files.update({"fixture.funscript": b"fixture", "sanitized-settings.json": b"{}"})
        receipt = dict(schemaVersion=1, kind="windows-capture-return",
                       files={name: hashlib.sha256(body).hexdigest() for name,body in files.items()})
        if tamper:
            files["fixture.funscript"] = b"changed after receipt"
        p = self.root/"return.zip"
        with zipfile.ZipFile(p, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("reference/", b"")
            for name,body in files.items():
                archive.writestr(name,body)
            archive.writestr("receipt.json", b"\xef\xbb\xbf" + json.dumps(receipt).encode())
            if extra:
                with warnings.catch_warnings():
                    warnings.simplefilter("ignore", UserWarning)
                    archive.writestr(extra,b"untrusted entry")
        return p, receipt["files"]

    def test_return_zip_has_exact_expected_members_and_integrity(self):
        p, expected = self.zip_return()
        dest = self.root/"unpacked"
        self.assertEqual(expected, MODULE.unpack_bundle(p,dest))
        self.assertEqual(self.manifest, MODULE.validate_reference(dest/"reference", self.expected_hash))
        changed,_ = self.zip_return(tamper=True)
        with self.assertRaisesRegex(ValueError, "receipt does not match"):
            MODULE.unpack_bundle(changed,self.root/"tampered")

    def test_return_zip_rejects_duplicate_and_traversal_before_extraction(self):
        for invalid in ("reference/frames.csv", "reference/../../outside.txt", "secrets.json"):
            p,_ = self.zip_return(extra=invalid)
            dest = self.root/"do-not-extract"
            with self.assertRaisesRegex(ValueError, "duplicate|unsafe"):
                MODULE.unpack_bundle(p,dest)
            self.assertFalse(dest.exists())
