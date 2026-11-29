import hashlib
import json
from pathlib import Path
import runpy
import tempfile
import unittest


stage = runpy.run_path(str(Path(__file__).resolve().parents[1] / "stage-update-bridges.py"))["stage"]


class UpdateBridgeStagingTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.previous = Path(directory.name) / "previous"
        self.output = Path(directory.name) / "new release"
        self.previous.mkdir()
        self.output.mkdir()

    def package(self, version):
        exe = self.previous / f"BigBrother-{version}-Client-Update.exe"
        data = version.encode()
        exe.write_bytes(data)
        exe.with_suffix(".manifest.json").write_text(json.dumps({
            "file": exe.name, "version": version, "size": len(data), "sha256": hashlib.sha256(data).hexdigest(),
        }))
        return exe

    def test_later_build_can_reuse_both_historical_packages(self):
        for version in ("3.0.1", "2.2.1"):
            self.package(version)
        stage(self.output, self.previous)
        for file in self.previous.iterdir():
            self.assertEqual((self.output / file.name).read_bytes(), file.read_bytes())
        stage(self.output, self.output)

    def test_missing_inventory_bridge_fails_before_publication(self):
        with self.assertRaisesRegex(ValueError, "BB_UPDATE_BRIDGES"):
            stage(self.output, self.previous)
        self.assertEqual(list(self.output.iterdir()), [])

    def test_damaged_same_size_bridge_is_rejected(self):
        exe = self.package("3.0.1")
        exe.write_bytes(b"0.0.0")
        with self.assertRaisesRegex(ValueError, "Invalid compatibility package"):
            stage(self.output, self.previous)
        self.assertFalse((self.output / exe.name).exists())
