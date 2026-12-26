import hashlib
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

            install = Path(directory) / "drive_c" / "Program Files" / "BigBrother"
            log = Path(directory) / "drive_c" / "setup-test.log"

            def install_with(tasks, *options, expect_success=True):
                result = subprocess.run(
                    ["wine", str(setup), "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES",
                     "/NORESTART", r"/LOG=C:\setup-test.log", tasks, *options],
                    env=env, stdout=subprocess.DEVNULL, timeout=120,
                )
                report = log.read_text(encoding="utf-8-sig", errors="replace")
                self.assertEqual(result.returncode == 0, expect_success, report[-4096:])
                return report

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
                        install_with(tasks)
                        self.assertTrue((install / "Installer" / "BigBrother Installer.exe").is_file())
                        for worker in ("BigBrother Firewall Worker.exe", "BigBrother Web Proxy Worker.exe"):
                            self.assertTrue((install / worker).is_file(), worker)
                        for service, expected in [("BigBrother Client", backend), ("BigBrother Firewall", firewall)]:
                            key = rf"HKLM\SYSTEM\CurrentControlSet\Services\{service}"
                            value = run("wine", "reg", "query", key, "/v", "Start", capture=True)
                            self.assertRegex(value, rf"REG_DWORD\s+0x{expected}\b")
                policy = install / "config" / "config.ini"
                def policy_flag(key="auto_disable"):
                    import configparser
                    settings = configparser.ConfigParser()
                    settings.read(policy, encoding="utf-8-sig")
                    return settings.getboolean("filtration", key, fallback=True if key == "auto_disable" else None)
                self.assertTrue(policy_flag())
                self.assertIs(policy_flag("inspect_web_names"), True)
                install_with("/OFFLINEFILTERING=enforce", "/WEBFILTERING=ip")
                self.assertIs(policy_flag("inspect_web_names"), False)
                self.assertFalse(policy_flag())
                install_with("/MERGETASKS=!startclientservice")
                self.assertFalse(policy_flag())
                self.assertIs(policy_flag("inspect_web_names"), False)
                install_with("/OFFLINEFILTERING=pause", "/WEBFILTERING=direct")
                self.assertIs(policy_flag("inspect_web_names"), True)
                self.assertTrue(policy_flag())
                with self.subTest("failed storage preparation restores prior files and service settings"):
                    version = install / "client-version.txt"
                    version.write_bytes(b"previous-installation")
                    config = install / "config" / ("long" * 36)
                    config.mkdir()
                    oversized = config / ("path" * 36)
                    oversized.write_text("fixture exceeds the native storage path limit")
                    report = install_with("/TASKS=serviceautomatic,firewallautomatic", expect_success=False)
                    self.assertIn("Secret permissions setup failed", report)
                    self.assertEqual(version.read_bytes(), b"previous-installation")
                    for service in ("BigBrother Client", "BigBrother Firewall"):
                        key = rf"HKLM\SYSTEM\CurrentControlSet\Services\{service}"
                        self.assertRegex(run("wine", "reg", "query", key, "/v", "Start", capture=True),
                                         r"REG_DWORD\s+0x3\b")
                    journal = install.parent / "BigBrother Setup Recovery" / "Client"
                    files = journal / "files"
                    files.mkdir(parents=True)
                    saved = b"previous-version-before-interruption"
                    (files / version.name).write_bytes(saved)
                    state = [
                        "[installation]", r"path=C:\Program Files\BigBrother", "count=1",
                        "[policy]", "inspection=0",
                        "[names]", "0=" + version.name, "[files]",
                        version.name + "=" + hashlib.sha256(saved).hexdigest(),
                    ]
                    for service, image in (("BigBrother Client", "BigBrother Client Daemon.exe"),
                                           ("BigBrother Firewall", "BigBrother Firewall.exe")):
                        state.extend([f"[{service}]", "exists=1", "running=0", "mode=3",
                                      f'image=="C:\\Program Files\\BigBrother\\{image}"'])
                    (journal / "state.ini").write_text("\r\n".join(state) + "\r\n")
                    (journal / "pending").write_text("1")
                    version.write_bytes(b"interrupted-replacement")
                    install_with("/TASKS=serviceautomatic", expect_success=False)
                    self.assertEqual(version.read_bytes(), saved)
                    self.assertIs(policy_flag("inspect_web_names"), False)
                    self.assertFalse((journal / "pending").exists())

                    oversized.unlink()
                    config.rmdir()
                    install_with("/TASKS=servicemanual")
                    self.assertNotEqual(version.read_bytes(), b"previous-installation")
            finally:
                subprocess.run(["wineserver", "-k"], env=env, check=False)
                subprocess.run(["wineserver", "-w"], env=env, check=False, timeout=30)
