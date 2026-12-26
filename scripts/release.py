"""Build inputs, run qualification suites, and promote an exact local release candidate."""

import argparse
import ctypes
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CONFIG = "Release"
DLLS = (
    "D3DCompiler_47_cor3.dll",
    "PenImc_cor3.dll",
    "PresentationNative_cor3.dll",
    "vcruntime140_cor3.dll",
    "wpfgfx_cor3.dll",
)
HISTORICAL = ("2.2.1", "3.0.1")
MANUAL = (
    "services",
    "ntfs",
    "driver",
    "rdp",
    "notifications",
    "offline-profiles",
    "mixed-install",
    "baseline-to-latest",
    "standalone-update",
    "module-changes",
    "update-rollback",
    "interrupted-recovery",
)
NATIVE = (
    "release-public.pem",
    "BigBrother Web Proxy.exe",
    "BigBrother Web Proxy Worker.exe",
    "BigBrother Firewall.exe",
    "BigBrother Firewall Worker.exe",
    "BigBrother Notifications.exe",
    "BigBrother Process Monitor.exe",
    "BigBrother Client Daemon.exe",
    "BigBrother Server Daemon.exe",
    "WinDivert.dll",
    "WinDivert64.sys",
)


def capture(*args):
    return subprocess.check_output(args, cwd=ROOT, text=True).strip()


def revision():
    if capture("git", "status", "--porcelain", "--untracked-files=normal"):
        raise ValueError("Release qualification requires a clean source revision.")
    return capture("git", "rev-parse", "HEAD")


def digest(path):
    if path.is_symlink() or not path.is_file():
        raise ValueError(f"Expected a regular release file at {path}")
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_json(path, value):
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as f:
        json.dump(value, f, indent=2, sort_keys=True)
        f.write("\n")
    os.replace(f.name, path)


def hashes(directory, names):
    return {name: digest(directory / name) for name in sorted(names)}


def frontfiles():
    yield "Installer/BigBrother Installer.exe"
    for product in ("Client", "Server"):
        for filename in (f"BigBrother {product}.exe", *DLLS):
            yield f"{product.lower()}-frontend/{filename}"


def frontends(payload):
    commit = revision()
    payload.mkdir(exist_ok=True, parents=True)
    with tempfile.TemporaryDirectory() as work:
        for product in ("Client", "Server"):
            side = product.lower()
            project = ROOT / "app" / side / "frontend" / f"BigBrother {product}.csproj"
            subprocess.run(
                [
                    "dotnet",
                    "publish",
                    project,
                    "-c",
                    CONFIG,
                    "-r",
                    "win-x64",
                    "--self-contained",
                    "true",
                    "-p:PublishSingleFile=true",
                    "--artifacts-path",
                    Path(work) / side,
                    "-o",
                    Path(work) / (side + "-frontend"),
                ],
                check=True,
                cwd=ROOT,
            )
        subprocess.run([
            "dotnet", "publish", ROOT / "app/client/installer", "-c", CONFIG,
            "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true",
            "--artifacts-path", Path(work) / "engine", "-o", Path(work) / "Installer",
        ], check=True, cwd=ROOT)
        for name in frontfiles():
            (payload / name).parent.mkdir(exist_ok=True)
            shutil.copyfile(Path(work) / name, payload / name)
    if revision() != commit:
        raise ValueError("Checkout changed while building frontend applications")
    write_json(
        payload / "frontend-build.json",
        {
            "commit": commit,
            "sdk": capture("dotnet", "--version"),
            "configuration": CONFIG,
            "files": hashes(payload, frontfiles()),
        },
    )


def verify_frontends(payload):
    build = json.loads((payload / "frontend-build.json").read_text())
    if (
        build["commit"] != revision()
        or build["configuration"] != CONFIG
        or not build["sdk"]
        or build["files"] != hashes(payload, frontfiles())
    ):
        raise ValueError(
            "Frontend inputs do not match this revision/configuration. Run release.py frontends."
        )
    return build


def snapshot(payload, destination):
    build = verify_frontends(payload)
    names = set(NATIVE) | set(frontfiles()) | {"frontend-build.json"}
    # Read additional destinations declared by the update installer (such as nested components).
    definitions = (ROOT / "installer/client-payload-files.iss").read_text()
    for folder, filename in re.findall(
        r'^#emit PayloadFile\("([^"]*)", "([^"]+)"\)$', definitions, re.MULTILINE
    ):
        if filename == "client-version.txt" and not folder:
            continue
        path = Path("client-frontend" if folder == "GUI" else folder) / filename
        if path.is_absolute() or ".." in path.parts:
            raise ValueError(f"Invalid payload input {path}")
        names.add(path.as_posix())
    for name in sorted(names):
        (destination / name).parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(payload / name, destination / name)
    if verify_frontends(destination) != build:
        raise ValueError("Frontend inputs changed while staging")
    (destination / "client-version.txt").write_text((ROOT / "VERSION").read_text().strip() + "\n")


CHECKSUMS = "SHA256SUMS"


def packages(version):
    names = {f"BigBrother-{version}-Server-Setup.exe", f"BigBrother-{version}-Client-Update.bbupdate"}
    for stem in {
        f"BigBrother-{version}-Client-Update",
        f"BigBrother-{version}-Client-Setup",
    }:
        names.update((stem + ".exe", stem + ".manifest.json"))
    return names | {CHECKSUMS}


def checksum_text(sums):
    return "".join(f"{sums[name]}  {name}\n" for name in sorted(sums)
                   if name.endswith((".exe", ".bbupdate")))


def checksums(directory):
    version = (ROOT / "VERSION").read_text().strip()
    data = checksum_text(hashes(directory, packages(version) - {CHECKSUMS}))
    (directory / CHECKSUMS).write_bytes(data.encode("ascii"))
    print(f"Publish {directory / CHECKSUMS} as a release asset for v{version}")
    print(data, end="")


def check_packages(directory, version):
    sums = hashes(directory, packages(version))
    if (directory / CHECKSUMS).read_bytes() != checksum_text(sums).encode("ascii"):
        raise ValueError("SHA256SUMS does not match the release artifacts")
    for name in sums:
        if name.endswith(".manifest.json"):
            manifest = json.loads((directory / name).read_text(encoding="utf-8-sig"))
            exe = name.removesuffix(".manifest.json") + ".exe"
            if (
                manifest["file"] != exe
                or manifest["sha256"] != sums[exe]
                or manifest["size"] != (directory / exe).stat().st_size
                or manifest["version"] != exe.split("-")[1]
            ):
                raise ValueError(f"Invalid manifest for {exe}")
    return sums


def validator_files():
    index = json.loads((ROOT / "scripts/tests/update-compatibility/historical-sources.json").read_text())
    for version, revision_id in index["RELEASES"].items():
        modern = version == "3.0.0"
        frontend = ("app/" if modern else "") + "client/frontend/Services/"
        installer = ("installer/" if modern else "") + "BigBrother-Client-Update.iss"
        for path in (frontend + "ClientUpdates.cs", frontend + "UpdateFiles.cs", installer):
            yield f"validators/{version}/{Path(path).name}", f"{revision_id}:{path}"
    for name, blob in index["INVENTORY_301_BLOBS"].items():
        yield f"validators/3.0.1/{name}", blob


def archive(source, destination):
    destination.parent.mkdir(exist_ok=True, parents=True)
    if destination.exists():
        raise ValueError(f"Historical archive already exists at {destination}")
    with tempfile.TemporaryDirectory(dir=destination.parent) as temp:
        stage = Path(temp) / "archive"
        stage.mkdir()
        for version in HISTORICAL:
            stem = f"BigBrother-{version}-Client-Update"
            for suffix in (".exe", ".manifest.json"):
                shutil.copyfile(source / (stem + suffix), stage / (stem + suffix))
        sums = hashes(stage, (p.name for p in stage.iterdir()))
        for version in HISTORICAL:
            stem = f"BigBrother-{version}-Client-Update"
            data = json.loads((stage / (stem + ".manifest.json")).read_text(encoding="utf-8-sig"))
            if (data["version"], data["file"], data["size"], data["sha256"]) != (
                version,
                stem + ".exe",
                (stage / (stem + ".exe")).stat().st_size,
                sums[stem + ".exe"],
            ):
                raise ValueError(f"Invalid historical package for {version}")
        for name, object_id in validator_files():
            path = stage / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(subprocess.check_output(["git", "cat-file", "blob", object_id], cwd=ROOT))
            sums[name] = digest(path)
        write_json(stage / "historical-hashes.json", sums)
        stage.rename(destination)


def verify_archive(directory, candidate=None):
    sums = json.loads((directory / "historical-hashes.json").read_text())
    expected = {f"BigBrother-{v}-Client-Update{s}" for v in HISTORICAL for s in (".manifest.json", ".exe")}
    validators = {name for name, _ in validator_files()}
    if sums != hashes(directory, expected | validators):
        raise ValueError(f"Historical archive contents differ from the hash index at {directory}")
    if candidate is not None and hashes(candidate, expected) != {name: sums[name] for name in expected}:
        raise ValueError("Historical bridge bytes differ from the qualified archive")


def resolve_archive(dist, override):
    directory = Path(override).absolute() if override else dist / "historical-archive"
    if not override and not directory.exists():
        shipped = dist / "installers"
        required = [f"BigBrother-{v}-Client-Update{s}" for v in HISTORICAL for s in (".exe", ".manifest.json")]
        if not all((shipped / name).is_file() for name in required):
            raise ValueError(f"Place the original 2.2.1 and 3.0.1 Client Updates and manifests in {shipped}, "
                             f"or set BB_UPDATE_BRIDGES to a verified historical archive.")
        try:
            archive(shipped, directory)
        except (OSError, ValueError):
            # A concurrent build can publish the complete archive first.
            if not (directory / "historical-hashes.json").is_file():
                raise
    if not (directory / "historical-hashes.json").is_file():
        raise ValueError(f"Missing historical archive index at {directory}. "
                         "See docs/INSTALLERS.md to initialize a verified archive.")
    verify_archive(directory)
    return directory


def python_tests(patterns, require_all):
    suite = unittest.TestSuite()
    for pat in patterns:
        cases = unittest.defaultTestLoader.discover(str(ROOT / "scripts/tests"), pattern=pat)
        if cases.countTestCases() == 0:
            raise ValueError(f"No Python tests matched {pat}")
        suite.addTests(cases)
    run = unittest.TextTestRunner(verbosity=2).run(suite)
    if not run.wasSuccessful() or not run.testsRun or (require_all and run.skipped):
        raise ValueError("Required Python tests failed, skipped or were missing")
    return {"tests": run.testsRun, "skipped": {test.id(): reason for test, reason in run.skipped}}


def managed(projects):
    # Unix named pipes use TMPDIR as part of their socket name (108 bytes on Linux).
    with tempfile.TemporaryDirectory(dir="/tmp" if sys.platform.startswith("linux") else None) as temp:
        env = os.environ.copy()
        if sys.platform.startswith("linux"):
            env["TMPDIR"] = temp
        for project in projects:
            subprocess.run(["dotnet", "run", "--project", project, "-c", CONFIG], cwd=ROOT, env=env, check=True)



def portable(release=False):
    subprocess.run(["go", "test", "-count=1", "-race", "./..."], cwd=ROOT / "app/client/web-proxy", check=True)
    subprocess.run(["go", "test", "-count=1", "-race", "./..."], cwd=ROOT / "app/server/backend", check=True)
    managed(
        [
            "app/client/frontend.tests",
            "app/client/updates.tests",
            "app/server/frontend.tests",
            "app/server/whitelist.tests",
            "lib/cs/BigBrother.Frontend.Shared.Tests",
            "compat/client-update-bridge/tests",
        ]
    )
    if not release:
        return python_tests(["*_test.py"], False)
    required = ("standalone_update_test.py", "installer_service_startup_test.py")
    others = [p.name for p in (ROOT / "scripts/tests").glob("*_test.py") if p.name not in (*required, "update_compatibility_test.py")]
    return {"package": python_tests(required, True), "portable": python_tests(others, False)}


def package_suite(candidate, payload):
    version = (ROOT / "VERSION").read_text().strip()
    files = check_packages(candidate, version)
    build = verify_frontends(payload)
    os.environ.update(
        BB_STANDALONE_UPDATE=str(candidate / f"BigBrother-{version}-Client-Update.exe"),
        BB_CLIENT_SETUP=str(candidate / f"BigBrother-{version}-Client-Setup.exe"),
        BB_TEST_BUNDLE=str(candidate / f"BigBrother-{version}-Client-Update.bbupdate"),
        BB_TEST_PUBLIC_KEY=str(payload / "release-public.pem"),
    )
    results = portable(release=True)
    if files != check_packages(candidate, version):
        raise ValueError("Package set changed during verification")
    write_json(
        candidate / "candidate.json",
        {
            "commit": revision(),
            "version": version,
            "configuration": CONFIG,
            "files": files,
            "frontend": build,
            "native": hashes(payload, NATIVE),
            "package_tests": results,
            "python": platform.python_version(),
            "wine": capture("wine", "--version"),
            "go": capture("go", "version"),
        },
    )


def candidate_record(candidate):
    record = json.loads((candidate / "candidate.json").read_text())
    if (
        record["commit"] != revision()
        or record["configuration"] != CONFIG
        or record["version"] != (ROOT / "VERSION").read_text().strip()
        or record["files"] != check_packages(candidate, record["version"])
    ):
        raise ValueError("Candidate files or revision changed")
    allowed = {*record["files"], "candidate.json", "windows.json"}
    if any(p.name not in allowed for p in candidate.iterdir()):
        raise ValueError("Unexpected files in candidate directory")
    return record


def windows_template(candidate, output):
    candidate_record(candidate)
    template = {
        "candidate_sha256": digest(candidate / "candidate.json"),
        "checks": {name: {"status": "pending", "evidence": f"{name}.txt"} for name in MANUAL},
    }
    with output.open("x", encoding="utf-8") as file:
        json.dump(template, file, indent=2)
        file.write("\n")


def windows(candidate, manual):
    if sys.platform != "win32" or hasattr(ctypes.windll.ntdll, "wine_get_version"):
        raise ValueError("Native Windows is required to record Windows qualification")
    record = candidate_record(candidate)
    # The operator supplies results from VM snapshots, including the interactive SMB upgrade.
    observed = json.loads(manual.read_text(encoding="utf-8-sig"))
    if observed["candidate_sha256"] != digest(candidate / "candidate.json"):
        raise ValueError("Windows VM results belong to a different candidate")
    checks = {}
    for case in MANUAL:
        item = observed["checks"].get(case, {})
        if item.get("status") != "passed" or not item.get("evidence"):
            raise ValueError(f"Missing successful native Windows evidence for {case}")
        log = (manual.parent / item["evidence"]).resolve(strict=True)
        if not log.is_relative_to(manual.parent.resolve()) or log.stat().st_size == 0:
            raise ValueError(f"Invalid evidence path for {case}")
        checks[case] = {"status": "passed", "evidence": item["evidence"], "sha256": digest(log)}
    managed(["lib/cs/BigBrother.Frontend.Wpf.Tests", "app/server/frontend.wpf.tests"])
    with tempfile.TemporaryDirectory() as temp:
        subprocess.run(["dotnet", "publish", ROOT / "app/client/updates.windows.tests", "-c", CONFIG,
                        "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true",
                        "-o", temp], check=True, cwd=ROOT)
        subprocess.run([Path(temp) / "BigBrother.Updates.Windows.Tests.exe", "--test"], check=True)
    subprocess.run(["go", "test", "-count=1", "./..."], cwd=ROOT / "app/server/backend", check=True)
    subprocess.run([sys.executable, ROOT / "app/client/backend/tests/run_tests.py"], check=True)
    for exe in (
        "app/process-monitor/build/test.exe",
        "app/process-monitor/build/enforcement-test.exe",
        "app/notifications/build/tests.exe",
    ):
        subprocess.run([ROOT / exe], cwd=(ROOT / exe).parent, check=True)
    candidate_record(candidate)
    write_json(
        candidate / "windows.json",
        {
            "candidate_sha256": digest(candidate / "candidate.json"),
            "commit": record["commit"],
            "windows": platform.platform(),
            "dotnet": capture("dotnet", "--version"),
            "go": capture("go", "version"),
            "checks": checks,
        },
    )


def promote(candidate, output):
    import fcntl

    fd = os.open(output.parent, os.O_RDONLY)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX)
        exchange_candidate(candidate, output)
    finally:
        os.close(fd)


def exchange_candidate(candidate, output):
    record = candidate_record(candidate)
    acceptance = json.loads((candidate / "windows.json").read_text())
    if (
        acceptance["candidate_sha256"] != digest(candidate / "candidate.json")
        or acceptance["commit"] != record["commit"]
        or not acceptance["windows"]
        or any(
            acceptance["checks"].get(case, {}).get("status") != "passed"
            or not re.fullmatch(r"[a-f0-9]{64}", acceptance["checks"][case].get("sha256", ""))
            for case in MANUAL
        )
    ):
        raise ValueError("Windows qualification does not match the candidate")
    if (
        candidate.is_symlink()
        or output.is_symlink()
        or candidate.parent != output.parent
        or candidate == output
    ):
        raise ValueError("Use distinct sibling directories on the same filesystem for atomic promotion")
    if not output.exists():
        candidate.rename(output)
        return
    if not output.is_dir() or any(
        not p.is_file()
        or p.is_symlink()
        or not (
            p.name.startswith("BigBrother-")
            and p.suffix in {".exe", ".json", ".bbupdate"}
            or p.name in {"candidate.json", "windows.json", CHECKSUMS}
        )
        for p in output.iterdir()
    ):
        raise ValueError("Destination contains files outside the installer set")
    # Linux renameat2 swaps both directory entries in one filesystem operation.
    libc = ctypes.CDLL(None, use_errno=True)
    if not hasattr(libc, "renameat2"):
        raise ValueError("Atomic directory exchange requires Linux renameat2")
    if libc.renameat2(-100, os.fsencode(candidate), -100, os.fsencode(output), 2):
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error))
    previous = Path(tempfile.mkdtemp(prefix=".bb-previous.", dir=output.parent))
    candidate.rename(previous)
    print(f"Previous installer set retained in {previous}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    operations = {
        "frontends": (frontends, ["payload"]),
        "verify-frontends": (verify_frontends, ["payload"]),
        "snapshot": (snapshot, ["payload", "destination"]),
        "archive": (archive, ["source", "destination"]),
        "checksums": (checksums, ["directory"]),
        "packages": (package_suite, ["candidate", "payload"]),
        "portable": (portable, []),
        "windows-template": (windows_template, ["candidate", "output"]),
        "windows": (windows, ["candidate", "manual_results"]),
        "promote": (promote, ["candidate", "output"]),
    }
    for name, (_, parameters) in operations.items():
        sub = commands.add_parser(name)
        for arg in parameters:
            sub.add_argument(arg, type=Path)
    commands.add_parser("resolve-archive")
    args = vars(parser.parse_args())
    command = args.pop("command")
    if command == "resolve-archive":
        print(resolve_archive(ROOT / "dist", os.environ.get("BB_UPDATE_BRIDGES")))
        return
    print(
        f"Suite {command}, revision {capture('git', 'rev-parse', 'HEAD')}, Python {platform.python_version()}",
        flush=True,
    )
    action, _ = operations[command]
    action(*(p.absolute() for p in args.values()))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        sys.exit(str(error))
