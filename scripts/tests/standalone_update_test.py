"""Exercise the frozen extraction command and the incoming installer inventory."""
import os
import subprocess
import unittest

from update_compatibility_test import PackageChecks, ROOT


class StandaloneUpdateTests(PackageChecks, unittest.TestCase):
    @unittest.skipUnless(os.environ.get("BB_STANDALONE_UPDATE"), "requires a standalone update and Wine")
    def test_standalone_package(self):
        self.check_packages([("BB_STANDALONE_UPDATE", "current", None, None)])

    def check_first_inventory_reader(self, payload, version):
        for name in ("Installer/BigBrother Installer.exe", "BigBrother Client Daemon.exe",
                     "BigBrother Firewall.exe", "BigBrother Firewall Worker.exe",
                     "BigBrother Web Proxy.exe", "BigBrother Web Proxy Worker.exe",
                     "BigBrother Process Monitor.exe"):
            self.assertTrue((payload / name).is_file(), name)
        subprocess.run(["dotnet", "run", "--project", str(ROOT / "app/client/updates.tests"),
                        "-c", "Release", "--", "--verify-payload", str(payload), version], check=True)
