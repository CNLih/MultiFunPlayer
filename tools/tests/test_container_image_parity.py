import importlib.util
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location(
    "container_image_parity", Path(__file__).resolve().parents[1] / "check-container-image-parity.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
RELEASE = "registry.example:5000/mfp/server@sha256:" + "a" * 64
IMAGE = "sha256:" + "b" * 64
TIME = "2026-12-01T13:00:00.123456789Z"


def record(platform):
    linux = platform == "linux"
    return {"schemaVersion": 1, "kind": MODULE.CAPTURE_KIND, "platform": platform,
            "platformMarker": None if linux else "fnos", "releaseReference": RELEASE,
            "containerImageReference": RELEASE, "containerId": ("1" if linux else "2") * 64,
            "daemonIdSha256": ("3" if linux else "4") * 64, "runningImageId": IMAGE,
            "resolvedReleaseImageId": IMAGE, "running": True, "stableDuringCapture": True,
            "dockerOs": "linux", "imageOs": "linux", "dockerArchitecture": "amd64",
            "imageArchitecture": "amd64", "observedAtUtc": "2026-12-01T15:00:00Z",
            "containerStartedAt": TIME}


class ContainerImageParityTests(unittest.TestCase):
    def test_matching_running_image_has_narrow_scope(self):
        audit = MODULE.compare(record("linux"), record("fnos"), RELEASE)
        self.assertEqual("pass", audit["result"])
        self.assertEqual("same-architecture-running-image-identity-only", audit["scope"])
        self.assertTrue(audit["requiresOperatorHostProvenance"])

    def test_rejects_tag_reused_identity_bad_roles_paused_or_replaced_container(self):
        linux, fnos = record("linux"), record("fnos")
        for override in ({"containerImageReference": "mfp:latest"}, {"platformMarker": None},
                         {"running": False}, {"stableDuringCapture": False},
                         {"daemonIdSha256": linux["daemonIdSha256"]}, {"containerId": linux["containerId"]},
                         {"observedAtUtc": "2026-12-01T15:00:00"}, {"observedAtUtc": "2001-01-01T00:00:00Z"}):
            with self.subTest(override=override):
                self.assertEqual("fail", MODULE.compare(linux, fnos | override, RELEASE)["result"])

    def test_rejects_a_different_config_or_arch_even_with_the_same_manifest_pin(self):
        fnos = record("fnos")
        wrong_id = "sha256:" + "c" * 64
        for override in ({"runningImageId": wrong_id}, {"resolvedReleaseImageId": wrong_id},
                         {"runningImageId": wrong_id, "resolvedReleaseImageId": wrong_id},
                         {"imageArchitecture": "arm64", "dockerArchitecture": "arm64"}):
            with self.subTest(override=override):
                self.assertEqual("fail", MODULE.compare(record("linux"), fnos | override, RELEASE)["result"])

    def test_capture_uses_a_field_projection_and_resolves_the_expected_digest(self):
        snap = ["2" * 64, IMAGE, RELEASE, True, TIME, 0, False, False, "fnos"]
        out = [snap, ["raw docker daemon id", "linux", "x86_64"], [IMAGE, "linux", "amd64"], snap]
        stdout = [subprocess.CompletedProcess([], 0, "\n".join(map(json.dumps, xs))) for xs in out]
        with patch.object(MODULE.subprocess, "run", side_effect=stdout) as run:
            result = MODULE.observe("docker", "instance", "fnos", RELEASE)
        self.assertEqual(4, run.call_count)
        calls = [call.args[0] for call in run.call_args_list]
        self.assertEqual(calls[0], calls[-1])
        self.assertEqual(["docker", "container", "inspect", "--format"], calls[0][:4])
        self.assertIn('"MFP_PLATFORM="', calls[0][4])
        self.assertNotIn("{{json .Config.Env}}", calls[0][4])
        self.assertEqual(["docker", "image", "inspect", "--format"], calls[2][:4])
        self.assertEqual(["--", RELEASE], calls[2][-2:])
        self.assertNotIn("raw docker daemon id", json.dumps(result))
        self.assertEqual("amd64", result["imageArchitecture"])

    def test_capture_rejects_restart_during_snapshot(self):
        snap = ["2" * 64, IMAGE, RELEASE, True, TIME, 0, False, False, "fnos"]
        restart = snap.copy()
        restart[5] += 1
        with patch.object(MODULE, "fields", side_effect=[snap, ["daemon", "linux", "aarch64"],
                                                         [IMAGE, "linux", "arm64"], restart]):
            with self.assertRaisesRegex(ValueError, "not running stably"):
                MODULE.observe("docker", "instance", "fnos", RELEASE)

    def test_release_reference_rejects_a_tag_even_when_a_digest_is_also_supplied(self):
        self.assertTrue(MODULE.PIN.fullmatch(RELEASE))
        self.assertFalse(MODULE.PIN.fullmatch("mfp:latest"))
        self.assertFalse(MODULE.PIN.fullmatch("mfp:latest@sha256:" + "a" * 64))
