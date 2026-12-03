import io
import os
import subprocess
import tarfile
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / 'deploy/fnos/fnpack'
BUILDER = ROOT / 'deploy/fnos/build-fpk.sh'
VALIDATOR = ROOT / 'deploy/validate-fpk.sh'
PIN = 'registry.invalid:5000/my-project/multifunplayer@sha256:' + '3' * 64
WRONG = PIN[:-1] + '4'


def replace_image(text, image):
    return text.replace('${MFP_IMAGE:-multifunplayer:local}', image)


def make_fixture(path, compose):
    """Tar files from the repository template, without requiring fnpack or a registry."""
    application = io.BytesIO()
    with tarfile.open(fileobj=application, mode='w:gz') as payload:
        for entry in sorted((PROJECT / 'app').rglob('*')):
            if not entry.is_file():
                continue
            name = str(entry.relative_to(PROJECT / 'app'))
            if name == 'docker/docker-compose.yaml':
                data = compose.encode()
                info = tarfile.TarInfo(name)
                info.size = len(data)
                payload.addfile(info, io.BytesIO(data))
            else:
                payload.add(entry, arcname=name)
    data = application.getvalue()
    with tarfile.open(path, 'w:gz') as outer:
        for entry in PROJECT.iterdir():
            if entry.name != 'app':
                outer.add(entry, arcname=entry.name)
        info = tarfile.TarInfo('app.tgz')
        info.size = len(data)
        outer.addfile(info, io.BytesIO(data))


class FpkImagePinTests(unittest.TestCase):
    def test_builder_embeds_reference_in_staged_copy_without_mutating_template(self):
        template = PROJECT / 'app/docker/docker-compose.yaml'
        before = template.read_bytes()
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            fake = root / 'fnpack'
            fake.write_text('#!/bin/sh\nset -eu\ncp "$3/app/docker/docker-compose.yaml" docker-compose.yaml\n: > multifunplayer.fpk\n')
            fake.chmod(0o755)
            result = subprocess.run([BUILDER, '--image', PIN, '--output-dir', root / 'output'],
                                    env={**os.environ, 'FNPACK': str(fake)}, capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            compose = (root / 'output/docker-compose.yaml').read_text()
            self.assertIn(f'image: {PIN}\n', compose)
            self.assertNotIn('${MFP_IMAGE', compose)
            self.assertTrue((root / 'output/multifunplayer.fpk.sha256').is_file())
        self.assertEqual(before, template.read_bytes())

    def test_builder_rejects_tag_or_injected_newline_before_running_fnpack(self):
        for bad in ('multifunplayer:latest', PIN + '\n    privileged: true', ''):
            with self.subTest(image=bad):
                result = subprocess.run([BUILDER, '--image', bad], capture_output=True, text=True)
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertIn('64 lowercase hex', result.stderr)

    def test_validator_rejects_mismatched_or_ambiguous_embedded_image(self):
        original = (PROJECT / 'app/docker/docker-compose.yaml').read_text()
        with tempfile.TemporaryDirectory() as name:
            package = Path(name) / 'sample.fpk'
            compose = replace_image(original, PIN)
            make_fixture(package, compose)
            result = subprocess.run([VALIDATOR, package, '', PIN], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            result = subprocess.run([VALIDATOR, package, '', WRONG], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn('image mismatch', result.stderr)
            make_fixture(package, compose + '    image: bad:latest\n')
            result = subprocess.run([VALIDATOR, package], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn('exactly one', result.stderr)
