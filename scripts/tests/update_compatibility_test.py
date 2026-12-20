"""Run the shipped C# file-list checks. CI needs the release commits in its Git history."""
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import re
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
SOURCE_INDEX = json.loads((ROOT / "scripts/tests/update-compatibility/historical-sources.json").read_text())
RELEASES = SOURCE_INDEX["RELEASES"]
INVENTORY_301_BLOBS = SOURCE_INDEX["INVENTORY_301_BLOBS"]
FILE_ERROR = "The update payload is incomplete or contains unexpected files."
PACKAGE_CASES = [
    ("BB_COMPAT_BRIDGE_UPDATE", "bridge", "2.2.1", "2.2.0"),
    ("BB_COMPAT_FIXED_UPDATE", "fixed", "3.0.1", "3.0.0"),
    ("BB_COMPAT_MODERN_UPDATE", "current", None, None),
]


def archived_source(release, path):
    return subprocess.check_output(
        ["git", "show", f"{RELEASES[release]}:{path}"], cwd=ROOT, text=True,
    )


def section(source, start, end):
    offset = source.index(start)
    return source[offset:source.index(end, offset)]


def build_validators(directory):
    classes = []
    dispatch = []
    layouts = {}
    for version in RELEASES:
        modern = version == "3.0.0"
        sources = ("app/" if modern else "") + "client/frontend/Services/"
        code = archived_source(version, sources + "ClientUpdates.cs")
        declaration = section(code, "    private static readonly string[] PayloadFiles", "    };") + "    };"
        validation = section(code, "        var files = Directory.GetFiles(payload,", "        foreach (var directory")
        class_name = "Client" + version.replace(".", "_")
        classes.append(f"static class {class_name} {{\n{declaration}\npublic static void Validate(string payload) {{\n{validation}\n}}\n}}")
        dispatch.append(f'case "{version}": {class_name}.Validate(args[1]); break;')
        installer = archived_source(version, ("installer/" if modern else "") + "BigBrother-Client-Update.iss")
        files = re.findall(r'^Source: "[^"]+\\([^"\\]+)"; DestDir: "\{app\}([^"]*)"', installer, re.MULTILINE)
        layouts[version] = {PureWindowsPath(destination.lstrip("\\"), name).as_posix() for name, destination in files}

    # These releases share the same snapshot and path handling code.
    safe_paths = {
        archived_source(version, ("app/" if version == "3.0.0" else "") + "client/frontend/Services/UpdateFiles.cs")
        for version in RELEASES
    }
    for name, blob in INVENTORY_301_BLOBS.items():
        (directory / name).write_bytes(subprocess.check_output(["git", "cat-file", "blob", blob], cwd=ROOT))
    safe_paths.add((directory / "UpdateFiles.cs").read_text())
    if len(safe_paths) != 1:
        raise AssertionError("The pinned clients need separate UpdateFiles.cs sources.")
    dispatch.append('''case "3.0.1":
            var payload = UpdatePayload.Read(args[1], args[2]);
            if (args.Length == 5) {
                var snapshot = UpdateSnapshot.Capture(args[3], args[4], (_, _) => "");
                snapshot.Verify(args[3], args[4]);
                payload.Install(args[3], snapshot);
            }
            break;''')
    main = """
using frontend.Services;
try {
    switch (args[0]) {
%s
        default: throw new ArgumentException("Unknown client version.");
    }
    return 0;
} catch (IOException ex) {
    Console.Error.WriteLine(ex.Message);
    return 1;
}
%s
""" % ("\n".join(dispatch), "\n".join(classes))
    (directory / "Program.cs").write_text(main)
    project = directory / "HistoricalValidators.csproj"
    project.write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <EmbeddedResource Include="client-payload-v1.txt" LogicalName="BigBrother.Update.LegacyFiles" />
  </ItemGroup>
</Project>
""")
    build = subprocess.run(
        ["dotnet", "build", str(project), "-o", str(directory / "bin"), "-p:NuGetAudit=false"],
        cwd=directory, capture_output=True, text=True,
    )
    if build.returncode:
        raise RuntimeError(build.stdout + build.stderr)
    return directory / "bin/HistoricalValidators.dll", layouts


def write_layout(root, files):
    for relative in files:
        path = root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.touch()


def check_route_layout(installed, incoming):
    def directories(files):
        return {parent.as_posix().casefold() for name in files for parent in PureWindowsPath(name).parents}

    installed_files = {name.casefold() for name in installed}
    incoming_files = {name.casefold() for name in incoming}
    conflicts = (installed_files & directories(incoming)) | (incoming_files & directories(installed))
    if conflicts:
        raise ValueError(f"3.0.1 cannot safely roll back file/directory changes at {', '.join(sorted(conflicts))}. "
                         "Choose a new component path or migrate with full Client Setup.")


def manifest_for(package):
    metadata = json.loads(package.with_suffix(".manifest.json").read_text(encoding="utf-8-sig"))
    with package.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if (metadata["file"], metadata["size"], metadata["sha256"]) != (package.name, package.stat().st_size, digest):
        raise AssertionError(f"{package.name} does not match its publication manifest.")
    return metadata


class UpdateRouteLayoutTests(unittest.TestCase):
    def test_file_directory_conflicts(self):
        for old, new in [("GUI/Assets", "gui/assets/icon"),
                         ("gui/assets/icon", "GUI/Assets")]:
            with self.subTest(old=old, new=new), self.assertRaisesRegex(ValueError, "3.0.1.*gui/assets"):
                check_route_layout([old], [new])
        check_route_layout(["old", "gui/client"], ["new/deep/helper", "GUI/CLIENT"])


class PackageChecks:
    def check_packages(self, cases):
        with tempfile.TemporaryDirectory() as folder:
            prefix = Path(folder) / "wine"
            prefix.mkdir()
            env = dict(os.environ, WINEPREFIX=str(prefix), WINEDEBUG="-all", WINEDLLOVERRIDES="mscoree,mshtml=")

            def run(*args, check=True, capture=False):
                return subprocess.run(args, env=env, check=check, timeout=120,
                                      stdout=subprocess.PIPE if capture else subprocess.DEVNULL)

            def extract(package, name, *options, accepted=True):
                copied = prefix / "drive_c" / (name + ".exe")
                shutil.copyfile(package, copied)
                directory = prefix / "drive_c" / name
                directory.mkdir()
                result = run("wine", rf"C:\{copied.name}", "/EXTRACTONLY=1", rf"/DIR=C:\{name}",
                             "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", *options, check=accepted)
                if not accepted:
                    self.assertNotEqual(result.returncode, 0, "The extractor accepted a legacy request for a changed layout.")
                    self.assertEqual(list(directory.iterdir()), [])
                return directory

            installed_files = None
            try:
                run("wineserver", "-p")
                run("wine", "winecfg", "-v", "win11")
                for variable, name, package_version, layout in cases:
                    if not os.environ.get(variable):
                        continue
                    with self.subTest(package=name):
                        package = Path(os.environ[variable]).resolve(strict=True)
                        metadata = manifest_for(package)
                        if package_version:
                            self.assertEqual(metadata["version"], package_version)
                        options = [] if layout else ["/PAYLOADFORMAT=2"]
                        payload = extract(package, name, *options)
                        self.assertEqual((payload / "client-version.txt").read_text().strip(), metadata["version"])
                        if layout:
                            actual = {f.relative_to(payload).as_posix() for f in payload.rglob("*") if f.is_file()}
                            self.assertEqual(actual, self.layouts[layout])
                            if name == "fixed":
                                installed_files = actual
                            for version in RELEASES:
                                self.check_client(version, payload, self.layouts[version] == actual)
                        else:
                            inventory = self.check_inventory(payload)
                            if installed_files is not None:
                                check_route_layout(installed_files, inventory)
                                fixed = prefix / "drive_c/fixed"
                                driver = fixed / "WinDivert64.sys"
                                original = driver.stat()
                                subprocess.run(["dotnet", str(self.validators), "3.0.1", str(payload),
                                                metadata["version"], str(fixed), str(fixed.parent / "fixed-backup")],
                                               check=True, timeout=120)
                                self.assertEqual(self.check_inventory(fixed, installed=True), inventory)
                                self.assertEqual((fixed / "client-version.txt").read_text().strip(), metadata["version"])
                                with (fixed.parent / "fixed-backup" / driver.name).open("rb") as previous:
                                    same_driver = hashlib.file_digest(previous, "sha256").hexdigest() == inventory[driver.name]
                                if same_driver:
                                    self.assertTrue(os.path.samestat(driver.stat(), original))
                            self.check_first_inventory_reader(payload, metadata["version"])
                            self.check_evolved_package(payload, metadata["version"], run, extract)
                if os.environ.get("BB_COMPAT_BRIDGE_UPDATE") and os.environ.get("BB_CLIENT_SETUP"):
                    self.check_service_migration(prefix / "drive_c/bridge", Path(os.environ["BB_CLIENT_SETUP"]), run)
            finally:
                subprocess.run(["wineserver", "-k"], env=env, check=False)
                subprocess.run(["wineserver", "-w"], env=env, check=False, timeout=30)

    def read_inventory(self, inventory):
        hashes = {}
        for line in inventory.read_text(encoding="utf-8-sig").splitlines():
            digest, name = line.split("\t")
            self.assertNotIn(name, hashes)
            hashes[name] = digest
        return hashes

    def check_inventory(self, payload, installed=False):
        if os.environ.get("BB_TEST_PUBLIC_KEY"):
            self.assertEqual((payload / "release-public.pem").read_bytes(),
                             Path(os.environ["BB_TEST_PUBLIC_KEY"]).read_bytes())
        inventory = payload / "client-payload-v2.txt"
        hashes = self.read_inventory(inventory)
        self.assertTrue({"GUI/BigBrother Client.exe", "BigBrother Client Daemon.exe", "client-version.txt"} <= hashes.keys())
        for name, digest in hashes.items():
            with (payload / name).open("rb") as stream:
                self.assertEqual(hashlib.file_digest(stream, "sha256").hexdigest(), digest, name)
        if not installed:
            actual = {path.relative_to(payload).as_posix() for path in payload.rglob("*")
                      if path.is_file() and path != inventory}
            self.assertEqual(hashes.keys(), actual)
        return hashes

    def check_evolved_package(self, extracted, version, run, extract):
        # Keep the release binaries; change only the installer's file declarations and compiler inputs.
        drive = extracted.parent
        source = drive / "future-source"
        scripts = shutil.copytree(ROOT / "installer", source / "installer")
        (source / "VERSION").write_text(version + "\n")
        inputs = drive / "future-input"
        shutil.copytree(extracted, inputs, copy_function=os.link)
        (inputs / "GUI").rename(inputs / "client-frontend")
        extra = Path("apps") / "Extra.exe"
        (inputs / extra.parent).mkdir(exist_ok=True)
        (inputs / extra).write_bytes(b"Future release component fixture")
        with (scripts / "client-payload-files.iss").open("a") as rules:
            rules.write('\n#emit PayloadFile("apps", "Extra.exe")\n')

        user_data = Path(os.environ.get("XDG_DATA_HOME", Path.home() / ".local/share"))
        compiler_prefix = Path(os.environ.get("INNO_WINEPREFIX", user_data / "bigbrother/inno-setup/wine"))
        compiler = Path(os.environ.get("INNO_ISCC", compiler_prefix / "drive_c/InnoSetup/ISCC.exe"))
        (drive / "future-output").mkdir()
        run("wine", str(compiler.resolve(strict=True)), "--quiet-progress", "--define=BuildJobs=2",
            r"--define=PayloadDir=C:\future-input", r"--output-dir=C:\future-output",
            r"C:\future-source\installer\BigBrother-Client-Update.iss")
        evolved = drive / "future-output" / f"BigBrother-{version}-Client-Update.exe"
        extract(evolved, "legacy-refusal", accepted=False)
        updated = extract(evolved, "future", "/PAYLOADFORMAT=2")
        self.assertEqual((updated / extra).read_bytes(), (inputs / extra).read_bytes())
        self.check_inventory(updated)
        self.check_first_inventory_reader(updated, version)
        subprocess.run([
            "dotnet", "run", "--project", str(ROOT / "app/client/updates.tests"),
            "-p:NuGetAudit=false", "--", "--verify-payload", str(updated), version,
        ], cwd=ROOT, check=True, timeout=120)


@unittest.skipUnless(shutil.which("dotnet"), "requires the .NET SDK")
class UpdateCompatibilityTests(PackageChecks, unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.work = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.work.cleanup)
        cls.validators, cls.layouts = build_validators(Path(cls.work.name))

    def check_client(self, version, payload, accepted):
        result = subprocess.run(["dotnet", str(self.validators), version, str(payload)], capture_output=True, text=True)
        self.assertEqual(result.returncode, 0 if accepted else 1, result.stderr)
        if not accepted:
            self.assertEqual(result.stderr.strip(), FILE_ERROR)

    def test_shipped_validators_detect_the_original_2x_to_3x_failure(self):
        legacy = self.layouts["2.2.0"]
        current = self.layouts["3.0.0"]
        self.assertEqual(len(legacy), 12)
        self.assertEqual(legacy | {"BigBrother Process Monitor.exe"}, current)
        for version in ("2.1.0", "2.1.1"):
            self.assertEqual(self.layouts[version], legacy)
        with tempfile.TemporaryDirectory() as root:
            for version in RELEASES:
                for label, layout, accepted in [
                    ("legacy", legacy, version != "3.0.0"),
                    ("monitor", current, version == "3.0.0"),
                    ("missing", self.layouts[version] - {"GUI/BigBrother Client.exe"}, False),
                    ("replaced", (self.layouts[version] - {"WinDivert.dll"}) | {"extra.dll"}, False),
                ]:
                    with self.subTest(client=version, package=label):
                        directory = Path(root) / version / label
                        write_layout(directory, layout)
                        self.check_client(version, directory, accepted)

    @unittest.skipUnless(any(os.environ.get(key) for key, *_ in PACKAGE_CASES),
                         "requires a built Client Update package and Wine")
    def test_published_packages(self):
        self.check_packages(PACKAGE_CASES)

    def check_first_inventory_reader(self, payload, version):
        subprocess.run(["dotnet", str(self.validators), "3.0.1", str(payload), version], check=True)

    def check_service_migration(self, installation, setup, run):
        metadata = manifest_for(setup)
        self.assertEqual((installation / "client-version.txt").read_text().strip(), "2.2.1")
        run("wine", "sc", "create", "BigBrother Firewall", "binPath=", r'"C:\bridge\BigBrother Firewall.exe"',
            "start=", "demand")
        state = {
            "client_sigkey.key": b"existing client identity",
            "config/config.ini": b"[server]\r\naddress=classroom.example\r\n",
            "whitelist.txt": b"classroom.example\r\n",
        }
        for name, content in state.items():
            path = installation / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)

        transaction = "af4672ba8c4d4daf98f0adafbf845770"
        work = installation.parent / "ProgramData" / "BigBrotherClientUpdates" / transaction
        work.mkdir(parents=True)
        journal = work / "transaction.json"
        journal.write_text(json.dumps({"Phase": "legacy-setup", "Install": r"C:\bridge"}))
        (installation / "WinDivert.dll").write_bytes(b"outdated library")
        # Keep a Windows read handle open without write or delete sharing during the migration.
        locker = installation.parent / "lock-driver.exe"
        subprocess.run(["x86_64-w64-mingw32-gcc", str(ROOT / "scripts/tests/update-compatibility/lock-driver.c"),
                        "-o", str(locker)], check=True)
        with subprocess.Popen(["wine", str(locker)], env=dict(os.environ, WINEPREFIX=str(installation.parents[1]),
                              WINEDEBUG="-all"), stdin=subprocess.PIPE, stdout=subprocess.PIPE) as lock:
            try:
                self.assertEqual(lock.stdout.readline().strip(), b"locked")
                run("wine", str(setup.resolve()), "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                    r"/DIR=C:\bridge", "/TASKS=servicemanual")
            finally:
                lock.communicate(b"\n", timeout=15)
        self.assertEqual(lock.returncode, 0)
        key = r"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\{23D8A0D8-6A0C-4D53-80D8-050C4CD2C1AB}_is1"
        location = run("wine", "reg", "query", key, "/v", "InstallLocation", capture=True)
        self.assertIn(rb"C:\bridge", location.stdout)
        receipt = run("wine", "reg", "query", key, "/v", "PreviousUpdateTransactions", capture=True)
        self.assertIn((transaction + "=" + hashlib.sha256(journal.read_bytes()).hexdigest()).encode(), receipt.stdout.lower())
        for name, content in state.items():
            self.assertEqual((installation / name).read_bytes(), content, name)
        self.assertEqual((installation / "client-version.txt").read_text().strip(), metadata["version"])
        installed = self.check_inventory(installation, installed=True)
        update_inventory = installation.parent / "current" / "client-payload-v2.txt"
        if update_inventory.exists():
            self.assertEqual(installed, self.read_inventory(update_inventory))
        for service, executable in (("BigBrother Client", "BigBrother Client Daemon.exe"),
                                    ("BigBrother Firewall", "BigBrother Firewall.exe")):
            key = rf"HKLM\SYSTEM\CurrentControlSet\Services\{service}"
            image = run("wine", "reg", "query", key, "/v", "ImagePath", capture=True)
            self.assertIn(("C:\\bridge\\" + executable).encode(), image.stdout)
            mode = run("wine", "reg", "query", key, "/v", "Start", capture=True)
            self.assertRegex(mode.stdout, rb"REG_DWORD\s+0x3\b")
