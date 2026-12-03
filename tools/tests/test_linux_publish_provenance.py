import importlib.util
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("linux_publish", Path(__file__).resolve().parents[1] / "check-linux-publish-provenance.py")
PUBLISH = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PUBLISH)


class LinuxPublishProvenanceTests(unittest.TestCase):
    def test_elf_check_distinguishes_architectures_and_rejects_invalid_formats(self):
        with tempfile.TemporaryDirectory() as folder:
            file = Path(folder) / "apphost"
            for arch in (62, 183):
                file.write_bytes(b"\x7fELF\x02\x01" + b"\0" * 12 + arch.to_bytes(2, "little"))
                self.assertEqual(arch, PUBLISH.elf_machine(file))
            for header in (b"not ELF", b"\x7fELF\x01\x01" + b"\0" * 14, b"\x7fELF\x02\x02" + b"\0" * 14):
                file.write_bytes(header)
                with self.assertRaisesRegex(ValueError, "expected little-endian ELF64"):
                    PUBLISH.elf_machine(file)

    def test_rejects_archive_bytes_that_differ_from_checksum_before_unpacking(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            archive = root / "multifunplayer-server-linux-x64.tar.gz"
            archive.write_bytes(b"contents named in original checksum")
            sidecar = archive.with_suffix(".gz.sha256")
            sidecar.write_text(f"{PUBLISH.digest(archive)}  {archive.name}\n", encoding="utf-8")
            archive.write_bytes(b"tampered contents")
            extract = root / "extract"
            with self.assertRaisesRegex(ValueError, "checksum did not match"):
                PUBLISH.check_archive(archive, "linux-x64", root, extract, "not-called", root, {})
            self.assertFalse(extract.exists())

    def test_web_payload_detects_missing_extra_and_modified_assets_beyond_the_entry(self):
        with tempfile.TemporaryDirectory() as folder:
            roots = [Path(folder) / name for name in ("frozen", "archive")]
            for root in roots:
                root.mkdir()
                (root / "index.html").write_bytes(b"entry")
                (root / "lazy.js").write_bytes(b"code")
            self.assertEqual({"index.html", "lazy.js"}, set(PUBLISH.check_web_payload(*roots)))
            lazy = roots[1] / "lazy.js"
            lazy.write_bytes(b"changed code")
            with self.assertRaisesRegex(ValueError, r"modified=\['lazy.js'\]"):
                PUBLISH.check_web_payload(*roots)
            lazy.unlink()
            (roots[1] / "unexpected.js").write_bytes(b"extra code")
            with self.assertRaisesRegex(ValueError, r"missing=\['lazy.js'\], extra=\['unexpected.js'\]"):
                PUBLISH.check_web_payload(*roots)
