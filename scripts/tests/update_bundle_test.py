import base64
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile


spec = importlib.util.spec_from_file_location("update_bundle", Path(__file__).resolve().parents[1] / "update_bundle.py")
builder = importlib.util.module_from_spec(spec)
spec.loader.exec_module(builder)


class UpdateBundleTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        environment = patch.dict(os.environ, XDG_DATA_HOME=str(self.root), BB_RELEASE_KEY="")
        environment.start()
        self.addCleanup(environment.stop)
        self.directory = self.root / "packages"
        self.directory.mkdir()
        self.version = "3.0.4"

    def create_packages(self):
        version = self.version
        path = self.directory / f"BigBrother-{version}-Client-Update.exe"
        data = path.name.encode()
        path.write_bytes(data)
        metadata = dict(version=version, file=path.name, size=len(data),
                        sha256=hashlib.sha256(data).hexdigest(), release_notes={"version": version, "sections": []})
        metadata["publication_format"] = 3
        path.with_suffix(".manifest.json").write_text(json.dumps(metadata))

    def verify(self, message, signature):
        sig = self.root / "check.sig"
        sig.write_bytes(signature)
        subprocess.run(["openssl", "dgst", "-sha256", "-verify", self.root / builder.PUBLIC_KEY, "-signature", sig],
                       input=message, capture_output=True, check=True)

    def test_build_signs_complete_release_with_persistent_private_key(self):
        key = builder.signing_key("Release")
        self.assertEqual(key.stat().st_mode & 0o077, 0)
        builder.prepare(self.root, key)
        public = (self.root / builder.PUBLIC_KEY).read_bytes()
        self.assertTrue(public.startswith(b"-----BEGIN PUBLIC KEY-----"))
        self.assertEqual(builder.public_key(builder.signing_key("Release")), public)
        self.create_packages()
        target = builder.bundle(self.directory, self.version, key, self.root)
        self.assertEqual(target.name, "BigBrother-3.0.4-Client-Update.bbupdate")
        self.assertFalse(list(self.directory.glob("*.sig")))
        with zipfile.ZipFile(target) as archive:
            self.assertEqual(sorted(archive.namelist()),
                             sorted(["release.json", "release.sig"] + [p.name for p in self.directory.glob("*.exe")]))
            raw = archive.read("release.json")
            self.verify(raw, base64.b64decode(archive.read("release.sig"), validate=True))
            data = json.loads(raw)
            self.assertEqual(data["publication_format"], 3)
            name = data["file"]
            exe = archive.read(name)
            self.assertEqual(exe, (self.directory / name).read_bytes())
            expected = f"BigBrother release v1\n{data['version']}\n{name}\n{len(exe)}\n{hashlib.sha256(exe).hexdigest()}\n"
            self.verify(expected.encode(), base64.b64decode(data["signature"], validate=True))
        saved = target.read_bytes()
        (self.directory / "BigBrother-3.0.4-Client-Update.exe").write_bytes(b"changed package")
        with self.assertRaisesRegex(ValueError, "differs"):
            builder.bundle(self.directory, self.version, key, self.root)
        self.assertEqual(target.read_bytes(), saved)

    def test_rotation_signs_both_index_and_payload_with_both_identities(self):
        old = builder.signing_key("Debug")
        new = builder.signing_key("Release")
        self.create_packages()
        builder.prepare(self.root, new)
        bundle = builder.bundle(self.directory, self.version, new, self.root, [old])
        with zipfile.ZipFile(bundle) as archive:
            raw = archive.read("release.json")
            manifest = json.loads(raw)
            index = archive.read("release.sig").split(b".")
            package = manifest["signature"].split(".")
            self.assertEqual((len(index), len(package)), (2, 2))
            for i, key in enumerate((new, old)):
                builder.prepare(self.root, key)
                self.verify(raw, base64.b64decode(index[i], validate=True))
                message = (f"BigBrother release v1\n{self.version}\n{manifest['file']}\n"
                           f"{manifest['size']}\n{manifest['sha256']}\n")
                self.verify(message.encode(), base64.b64decode(package[i], validate=True))

    def test_never_replace_or_switch_identity_silently(self):
        debug = builder.signing_key("Debug")
        release = builder.signing_key("Release")
        builder.prepare(self.root, release)
        with self.assertRaisesRegex(ValueError, "keys differ"):
            builder.bundle(self.directory, self.version, debug, self.root)
        os.environ["BB_RELEASE_KEY"] = str(release)
        self.assertEqual(builder.signing_key("Release"), release)
        self.assertEqual(builder.signing_key("Debug"), debug)
        release.chmod(0o644)
        with self.assertRaisesRegex(ValueError, "owner"):
            builder.signing_key("Release")
        release.unlink()
        with self.assertRaises(FileNotFoundError):
            builder.signing_key("Release")
        del os.environ["BB_RELEASE_KEY"]
        with self.assertRaisesRegex(ValueError, "Restore"):
            builder.signing_key("Release")
        self.assertFalse(release.exists())
