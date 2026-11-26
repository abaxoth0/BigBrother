import os
from pathlib import Path
import subprocess
import tempfile
import unittest


class InstallerServiceStartupTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get("BB_CLIENT_SETUP"), "requires a built Client Setup and Wine")
    def test_backend_and_firewall_startup_modes(self):
        setup = Path(os.environ["BB_CLIENT_SETUP"]).resolve(strict=True)
        with tempfile.TemporaryDirectory() as directory:
            env = dict(os.environ, WINEPREFIX=directory, WINEDEBUG="-all", WINEDLLOVERRIDES="mscoree,mshtml=")

            def run(*args, capture=False):
                return subprocess.run(
                    args, env=env, text=True, check=True, timeout=120,
                    stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                ).stdout

            try:
                run("wineserver", "-p")
                run("wine", "winecfg", "-v", "win11")
                cases = [
                    ("/MERGETASKS=!startclientservice", 2, 2),
                    ("/TASKS=serviceautomatic", 2, 3),
                    ("/TASKS=servicemanual,firewallautomatic", 3, 2),
                    ("/TASKS=servicemanual", 3, 3),
                    ("/MERGETASKS=!startclientservice", 3, 3),
                ]
                for tasks, backend, firewall in cases:
                    with self.subTest(tasks=tasks, backend=backend, firewall=firewall):
                        run("wine", str(setup), "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", tasks)
                        for service, expected in [("BigBrother Client", backend), ("BigBrother Firewall", firewall)]:
                            key = rf"HKLM\SYSTEM\CurrentControlSet\Services\{service}"
                            value = run("wine", "reg", "query", key, "/v", "Start", capture=True)
                            self.assertRegex(value, rf"REG_DWORD\s+0x{expected}\b")
            finally:
                subprocess.run(["wineserver", "-k"], env=env, check=False)
                subprocess.run(["wineserver", "-w"], env=env, check=False, timeout=30)
