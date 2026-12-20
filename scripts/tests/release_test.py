import importlib.util
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("release", Path(__file__).resolve().parents[1] / "release.py")
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleaseQualificationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.candidate = self.root / "candidate"
        self.candidate.mkdir()
        self.output = self.root / "installers"
        self.output.mkdir()
        self.previous = self.output / "BigBrother-previous-Server-Setup.exe"
        self.previous.write_bytes(b"previous")
        self.version = (release.ROOT / "VERSION").read_text().strip()
        self.addCleanup(patch.stopall)
        patch.object(release, "revision", return_value="verified-revision").start()
        for name in release.packages(self.version):
            if name.endswith((".exe", ".bbupdate")):
                (self.candidate / name).write_bytes(name.encode())
        for name in release.packages(self.version):
            if name.endswith(".manifest.json"):
                exe = name.removesuffix(".manifest.json") + ".exe"
                (self.candidate / name).write_text(
                    json.dumps(
                        {
                            "file": exe,
                            "size": len(exe),
                            "sha256": release.digest(self.candidate / exe),
                            "version": exe.split("-")[1],
                        }
                    )
                )
        release.checksums(self.candidate)
        self.record()

    def record(self):
        release.write_json(
            self.candidate / "candidate.json",
            {
                "commit": release.revision(),
                "version": self.version,
                "configuration": release.CONFIG,
                "files": release.check_packages(self.candidate, self.version),
            },
        )

    def windows(self):
        release.write_json(
            self.candidate / "windows.json",
            {
                "commit": release.revision(),
                "windows": "fixture",
                "candidate_sha256": release.digest(self.candidate / "candidate.json"),
                "checks": {name: {"status": "passed", "sha256": "d" * 64} for name in release.MANUAL},
            },
        )

    @unittest.skipUnless(release.sys.platform.startswith("linux"), "Unix socket path limit")
    def test_managed_suites_get_a_short_real_directory(self):
        def check(command, **kwargs):
            temp = Path(kwargs["env"]["TMPDIR"])
            self.assertTrue(temp.is_dir())
            self.assertEqual(temp.resolve(), temp)
            self.assertLess(len(str(temp / ("CoreFxPipe_" + "x" * 75)).encode()), 108)

        with patch.object(release.subprocess, "run", side_effect=check) as run:
            release.managed(["sample.csproj"])
            run.assert_called_once()

    def test_requires_windows_before_touching_previous_release(self):
        with self.assertRaises(FileNotFoundError):
            release.promote(self.candidate, self.output)
        self.assertEqual(self.previous.read_bytes(), b"previous")

    def test_atomic_exchange_retains_previous_set(self):
        self.windows()
        release.promote(self.candidate, self.output)
        (previous_dir,) = self.root.glob(".bb-previous.*")
        self.assertEqual((previous_dir / self.previous.name).read_bytes(), b"previous")
        self.assertFalse(self.candidate.exists())
        self.assertEqual(
            {p.name for p in self.output.iterdir()},
            release.packages(self.version) | {"candidate.json", "windows.json"},
        )

    def test_checksums_match_exact_release_files(self):
        asset = self.candidate / release.CHECKSUMS
        lines = asset.read_text().splitlines()
        names = [line.split("  ")[1] for line in lines]
        self.assertEqual(names, sorted(name for name in release.packages(self.version)
                                      if name.endswith((".exe", ".bbupdate"))))
        for line in lines:
            checksum, name = line.split("  ")
            self.assertEqual(checksum, release.digest(self.candidate / name))
        asset.write_text(lines[0] + "\n")
        with self.assertRaisesRegex(ValueError, "SHA256SUMS"):
            release.check_packages(self.candidate, self.version)

    def test_changed_update_bundle_blocks_promotion(self):
        self.windows()
        bundle = self.candidate / f"BigBrother-{self.version}-Client-Update.bbupdate"
        bundle.write_bytes(b"changed")
        with self.assertRaises(ValueError):
            release.promote(self.candidate, self.output)
        self.assertTrue(self.previous.is_file())

    def test_changed_candidate_or_failed_windows_check_blocks_promotion(self):
        self.windows()
        report = self.candidate / "windows.json"
        data = json.loads(report.read_text())
        data["checks"]["services"]["status"] = "failed"
        release.write_json(report, data)
        with self.assertRaises(ValueError):
            release.promote(self.candidate, self.output)
        self.windows()
        exe = self.candidate / f"BigBrother-{self.version}-Server-Setup.exe"
        exe.write_bytes(b"changed")
        with self.assertRaises(ValueError):
            release.promote(self.candidate, self.output)
        self.assertTrue(self.previous.is_file())

    def test_release_only_requires_current_artifacts(self):
        self.assertFalse(any(name.startswith(("BigBrother-2.", "BigBrother-3.0.1-"))
                             for name in release.packages("5.0.0")))

    def historical_fixtures(self):
        patch.object(release, "validator_files", return_value=[]).start()
        for version in release.HISTORICAL:
            path = self.candidate / f"BigBrother-{version}-Client-Update.exe"
            path.write_bytes(path.name.encode())
            path.with_suffix(".manifest.json").write_text(json.dumps({
                "version": version, "file": path.name, "size": path.stat().st_size,
                "sha256": release.digest(path),
            }))

    def test_rejects_archive_replacement_and_same_size_corruption(self):
        self.historical_fixtures()
        archive = self.root / "archive"
        release.archive(self.candidate, archive)
        release.verify_archive(archive, self.candidate)
        with self.assertRaises(ValueError):
            release.archive(self.candidate, archive)
        old = self.candidate / "BigBrother-2.2.1-Client-Update.exe"
        old.write_bytes(b"z" * old.stat().st_size)
        with self.assertRaises(ValueError):
            release.verify_archive(archive, self.candidate)

    def test_release_bootstraps_default_archive_then_uses_it_without_installers(self):
        self.historical_fixtures()
        dist = self.root / "dist"
        dist.mkdir()
        self.candidate.rename(dist / "installers")
        default = dist / "historical-archive"
        self.assertEqual(release.resolve_archive(dist, None), default)
        (dist / "installers").rename(self.candidate)
        self.assertEqual(release.resolve_archive(dist, None), default)
        release.verify_archive(default, self.candidate)

    def test_explicit_archive_overrides_default_and_invalid_override_fails(self):
        self.historical_fixtures()
        default = self.root / "historical-archive"
        release.archive(self.candidate, default)
        override = self.root / "external"
        with self.assertRaisesRegex(ValueError, "Missing historical archive index"):
            release.resolve_archive(self.root, override)
        release.archive(self.candidate, override)
        self.assertEqual(release.resolve_archive(self.root, override), override)
        old = override / "BigBrother-2.2.1-Client-Update.exe"
        old.write_bytes(b"z" * old.stat().st_size)
        with self.assertRaisesRegex(ValueError, "hash index"):
            release.resolve_archive(self.root, override)

    def test_missing_and_damaged_shipped_pairs_leave_no_partial_archive(self):
        self.historical_fixtures()
        with self.assertRaisesRegex(ValueError, "original 2.2.1 and 3.0.1"):
            release.resolve_archive(self.root, None)
        dist = self.root / "new"
        dist.mkdir()
        self.candidate.rename(dist / "installers")
        (dist / "installers/BigBrother-2.2.1-Client-Update.exe").write_bytes(b"damaged")
        with self.assertRaisesRegex(ValueError, "Invalid historical package"):
            release.resolve_archive(dist, None)
        self.assertFalse((dist / "historical-archive").exists())

    def test_checks_frontend_revision_configuration_and_all_binaries(self):
        for name in release.frontfiles():
            path = self.root / name
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(b"original")
        build = {
            "commit": release.revision(),
            "configuration": "Release",
            "sdk": "10",
            "files": release.hashes(self.root, release.frontfiles()),
        }
        for key, value in (("commit", "stale"), ("configuration", "Debug")):
            release.write_json(self.root / "frontend-build.json", build | {key: value})
            with self.assertRaises(ValueError):
                release.verify_frontends(self.root)
        release.write_json(self.root / "frontend-build.json", build)
        self.assertEqual(release.verify_frontends(self.root), build)
        (self.root / "client-frontend/wpfgfx_cor3.dll").write_bytes(b"changed")
        with self.assertRaises(ValueError):
            release.verify_frontends(self.root)
