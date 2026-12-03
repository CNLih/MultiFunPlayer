import importlib.util
from io import BytesIO
from pathlib import Path
import tarfile
import unittest

SPEC = importlib.util.spec_from_file_location('fpk_pair', Path(__file__).resolve().parents[1] / 'check-fpk-pair.py')
FPK = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(FPK)


def bundle(*entries):
    data = BytesIO()
    with tarfile.open(fileobj=data, mode='w:gz') as archive:
        for name, mode, content in entries:
            info = tarfile.TarInfo(name)
            info.mode = mode
            if content is None:
                info.type = tarfile.DIRTYPE
                archive.addfile(info)
            else:
                info.size = len(content)
                archive.addfile(info, BytesIO(content))
    return data.getvalue()


class FpkPairTests(unittest.TestCase):
    def test_inventory_preserves_hooks_and_directory_modes(self):
        result = FPK.inventory(bundle(('cmd', 0o755, None), ('cmd/main', 0o700, b'payload')))
        self.assertEqual({'cmd': (0o755, None), 'cmd/main': (0o700, b'payload')}, result)

    def test_rejects_duplicate_traversal_and_special_modes(self):
        file = ('cmd/main', 0o755, b'payload')
        for contents in ((file, file), (('../outside', 0o644, b'bad'),), (('cmd/main', 0o4755, b'bad'),)):
            with self.assertRaisesRegex(ValueError, 'unsafe, duplicate'):
                FPK.inventory(bundle(*contents))

    def test_only_one_manifest_platform_line_is_removed(self):
        self.assertEqual(b'version = 1.0.0\n', FPK.strip_platform(b'platform = x86\nversion = 1.0.0\n', 'x86'))
        with self.assertRaises(ValueError):
            FPK.strip_platform(b'platform=arm\nplatform=x86\n', 'x86')
