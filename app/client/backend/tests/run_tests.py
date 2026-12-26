"""Run the Windows backend and firewall regression executables."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

root = Path(__file__).resolve().parents[3]
backend = root / "client/backend"
env = os.environ.copy()
if sys.platform != "win32":
    env.setdefault("WINEPREFIX", "/tmp/bigbrother-client-tests-wine")
    env["WINEDEBUG"] = "-all"
    Path(env["WINEPREFIX"]).mkdir(parents=True, exist_ok=True)

if "--lifecycle-only" in sys.argv:
    if sys.platform == "win32":
        raise SystemExit("Run the service lifecycle fixture in an isolated Wine prefix.")
    fixture = backend / "build/service-lifecycle-test"
    # A failed lifecycle run can leave a disabled preference beside the fixture executables.
    with tempfile.TemporaryDirectory(prefix="bb-lifecycle-") as temporary:
        runtime = Path(temporary)
        (runtime / "GUI").mkdir()
        for name in ("BigBrother Firewall.exe", "BigBrother Firewall Worker.exe",
                     "BigBrother Web Proxy.exe", "BigBrother Web Proxy Worker.exe",
                     "BigBrother Client.exe", "BigBrother Client Daemon.exe", "GUI/BigBrother Client.exe"):
            shutil.copy2(fixture / name, runtime / name)
        subprocess.run(["wine", str(runtime / "BigBrother Client.exe")], cwd=runtime,
                       env=env, check=True, timeout=180)
    raise SystemExit(0)

cases = [
    ("build/controller-test/test.exe",),
    ("build/ipv6-setting-test/test.exe", "--write"),
    ("build/ipv6-setting-test/test.exe", "--read"),
    ("build/token-recovery-test/test.exe",),
    ("build/certificate-state-test/test.exe",),
    ("build/ini-sections-test/test.exe",),
    ("build/secret-permissions-test/test.exe",),
    ("build/notifications-test/test.exe",),
    ("build/notifications-test/test.exe", "--read-disabled"),
    ("build/whitelist-test/BigBrother Client.exe",),
    ("build/whitelist-test/BigBrother Installer.exe", "--installer"),
    ("build/policy-test/test.exe",),
    ("build/whitelist-sync-test/test.exe",),
    ("build/hub-test/test.exe",),
]
for case in cases:
    executable = backend / case[0]
    command = [str(executable), *case[1:]]
    if sys.platform != "win32":
        command.insert(0, "wine")
    print(f"Running {case[0]} {' '.join(case[1:])}", flush=True)
    subprocess.run(command, cwd=executable.parent, env=env, check=True, timeout=75)

for name in ("application_tcp", "web_identity", "web_flow", "allowlist", "ipv6_block", "whitelist_file", "dns_canary", "backend_lifetime"):
    executable = root / f"firewall/build/{name}_test.exe"
    command = [str(executable)] if sys.platform == "win32" else ["wine", str(executable)]
    subprocess.run(command, cwd=executable.parent, env=env, check=True, timeout=75)
subprocess.run([sys.executable, str(backend / "tests/certificate_probe_test.py")],
               env=env, check=True, timeout=90)
print("Backend, firewall and live TLS regressions passed.", flush=True)
