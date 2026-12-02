# Building Windows installers on Linux

Install Wine with 64-bit Windows support, Python 3, curl, and coreutils. For a headless
machine, also install Xvfb (`xvfb-run`). Then install the pinned Inno Setup 7.1.0
compiler:

```sh
scripts/install-inno-setup.sh
```

The script downloads the official release, checks its pinned SHA-256 checksum,
and silently installs it to `C:\InnoSetup` in a dedicated Wine prefix:
`${XDG_DATA_HOME:-$HOME/.local/share}/bigbrother/inno-setup/wine`.
It leaves your default Wine prefix alone. Set `INNO_WINEPREFIX` to use another
absolute prefix path; use the same setting for both installation and builds.
`INNO_ISCC` optionally selects an existing compiler by its absolute Linux path.
Wine and Inno Setup are build dependencies; target Windows computers need neither.

Build scripts and direct `make` builds use all available CPU cores reported by
`nproc`. C/C++ sources, mbedTLS and Go packages compile in parallel, and all three
installers use parallel LZMA2 compression. An explicit `make -jN` overrides the
default Make job count. Installer compression follows Inno Setup's
[block threading settings](https://jrsoftware.org/ishelp/topic_setup_lzmanumblockthreads.htm).

To build both installers from already published binaries:

```sh
scripts/build-installers.sh Release
scripts/build-installers.sh Release /path/to/payload /path/to/installers
```

The first argument is mandatory: `Debug` or `Release`. The remaining arguments
are the payload directory (default: repository `dist`), installer
output directory (default: repository `dist/installers`), and optional changelog
path (default: repository `CHANGELOG.md`). The version always comes from repository
`VERSION`. Notes come from the matching release heading, or `Unreleased` if that
release is absent. Paths containing
spaces work, and scripts can be invoked from outside the repository.

`scripts/build.sh <Debug|Release> [output-dir]` builds the daemons and notification
helper. Debug builds include debug/trace logs and debugging symbols; Release
builds compile out debug/trace logging and use optimized code. Normal information,
warning, error and firewall blocked logs remain available. Direct Makefile builds
accept `debug` and `release` targets and default to `debug`. Objects are stored
separately for each configuration so switching modes does not reuse the other
mode's code. Successful builds write `build-configuration.txt` into the payload;
installer builds require that marker to match their configuration argument.

All application binaries must be rebuilt for the version in `VERSION`. The compiler
checks their embedded product versions and rejects stale payloads. In Visual Studio
in the Windows VM, publish each frontend application with its **FolderProfile**
and the matching Debug or Release configuration. The profiles write directly to
`dist/{client,server}-frontend`. The shared MSBuild files read `VERSION`
automatically; no shell command or version edit in Visual Studio is needed.
See [VERSIONING.md](VERSIONING.md) for the release workflow.

The payload must contain:

- `BigBrother Firewall.exe`, `WinDivert.dll`, and `WinDivert64.sys`
- `BigBrother Client Daemon.exe` and `BigBrother Server Daemon.exe`
- `BigBrother Notifications.exe` (built by `make -C app/notifications`)
- `client-frontend/BigBrother Client.exe` (prebuilt self-contained single file)
- `server-frontend/BigBrother Server.exe` (prebuilt self-contained single file)

Missing required files fail the build. Each installer packages its prebuilt frontend
executable and these five required native WPF DLLs from the same frontend directory:

- `D3DCompiler_47_cor3.dll`
- `PenImc_cor3.dll`
- `PresentationNative_cor3.dll`
- `vcruntime140_cor3.dll`
- `wpfgfx_cor3.dll`

Missing native DLLs also fail the build. Setup replaces the listed GUI files individually and preserves unrelated files.
The WinDivert development library is not installed on target machines.

To rebuild daemons and installers using the prebuilt frontend executables in
repository `dist/{client,server}-frontend`:

```sh
scripts/publish.sh Release
scripts/publish.sh Release /path/to/payload
```

The script does not rebuild frontends. With a custom payload directory it copies
the prebuilt executables and their five native DLLs from repository `dist` into
that directory. For Release, it also extracts the built update packages and runs
the historical client validators before reporting success. This check needs Python
3.11 or later, the .NET 10 SDK and a checkout containing the release history.
It places installers in `<payload>/installers` and fails if the
compiler is unavailable or either installer cannot compile. The outputs are:

- `BigBrother-<version>-Client-Setup.exe` and its `.manifest.json`
- `BigBrother-<version>-Server-Setup.exe`
- `BigBrother-<version>-Client-Update.exe` and `BigBrother-<version>-Client-Update.manifest.json`
- The 2.2.1 and 3.0.1 compatibility update packages and their manifests. For
  later releases, set `BB_UPDATE_BRIDGES` to the archived package directory.

Client update publication, local staging, elevation and rollback are described
in [CLIENT-UPDATES.md](CLIENT-UPDATES.md).

# Installation and upgrades

Both installers require administrator privileges and x64-compatible Windows.
They keep the existing default locations (`Program Files\BigBrother` for the
client, `Program Files\BigBrother Server` for the server), with frontends in `GUI`.
Desktop and Start menu shortcuts launch the corresponding frontend.

> [!CAUTION]
> **Configure browser DNS before enabling filtration on a client.** In Firefox,
> use Default Protection or turn DoH off; Increased/Max Protection ignores the
> canary. In Chrome, Edge and other Chromium/Blink browsers, turn Secure DNS off:
> explicitly selecting a provider or custom DoH URL enforces encrypted DNS without
> ordinary DNS fallback. Automatic mode can fall back but does not honor Firefox's
> canary. Also check OS-level encrypted DNS, DNS apps, VPNs and proxies. See the
> [browser setup and compatibility guide](guide/usage-ru.md#sec-browser-dns).

Both backends launch `BigBrother Notifications.exe` from their installation
directory to deliver Windows notifications independently of the frontends.
When running as a LocalSystem service, the helper starts a display process with
the signed-in user's token in each active console or Remote Desktop session.
The helper uses C++ and the Windows Runtime toast APIs, with separate
`BigBrother.Client` and `BigBrother.Server` identities. The installer puts the
AUMID and a stub toast activator CLSID on each Start menu shortcut and registers
its activation protocol and desktop notification identity. The helper also
registers the identity's display name and activator for the signed-in user,
including when an existing shortcut is reused. Toasts persist in Notification Center; clicking one
opens the corresponding GUI. Neither GUI needs to be running to send a toast.
It never displays UI as SYSTEM. Events without an active user session are not
replayed at logon. Windows notification settings and Do Not Disturb still apply.

For standalone builds, the helper automatically registers a per-user Start menu
shortcut and protocol when machine-wide registration is absent. Run
`"BigBrother Notifications.exe" --unregister Client` (or `Server`) as that user
to remove these standalone registrations before deleting or moving the build.
The helper and C API are built with MinGW C++17; the runtime is linked statically,
so no additional C++ runtime DLLs need to be shipped. The C++20 client backend links
`app/notifications/build/libbbnotify.a` through the shared `lib/common/notify.h` interface.
The notification app lives in the `app/notifications/` directory, with its
internal headers in `include/`, implementation files in `src/`, Windows resources
in `resources/`, tests in `tests/`, and generated files in `build/`.

Launching `BigBrother Notifications.exe` without arguments or with `--show`
sends a test toast using the Client identity. `--show Client`, `--show Server`
and `--test Client|Server` select the identity explicitly. These commands also
work when launched directly from Command Prompt. The helper attaches to the
parent console and prints its build time, executable path, selected identity,
Windows session, registration steps, submission result and asynchronous errors.
Tests in the interactive process wait up to five seconds for asynchronous errors. Notification
settings are read only as an optional diagnostic after submission.
When launched by double-click, a failed test shows an error dialog instead.
`--help` lists commands and `--version` prints build information.
The separate `tests.exe` validates payloads; it does not send notifications.

To select the identity explicitly on Windows, run this from the installation directory in PowerShell,
first as the signed-in user, then as SYSTEM to exercise service delivery.
To wait for completion in Command Prompt and inspect the exit status:

```bat
start "" /wait "BigBrother Notifications.exe" --show
echo %ERRORLEVEL%
```

In PowerShell:

```powershell
$test = Start-Process '.\BigBrother Notifications.exe' -ArgumentList '--test', 'Client' -Wait -PassThru
$test.ExitCode
```

Use `Server` for the server installation. Zero means that Windows accepted the
toast request, not that the user saw a banner. The helper reports nonzero exit
codes for failed session launches and WinRT delivery errors. Windows enforces
notification preferences when the toast is submitted; the helper does not
require an existing notification-settings record before submitting the first toast.
Client delivery errors go to the backend log; the server records the helper's
exit status and diagnostic output. Debug builds include manual-test traces;
Release builds omit those traces. All errors are also
written to `%LOCALAPPDATA%\BigBrother\notifications.log` with timestamps and
process IDs. The file rotates at approximately 64 KiB to `notifications.log.old`.
A manual service-context test with no active signed-in session reports an error
instead of reporting success without submitting anything.
Wine can verify transport, C integration, shortcut creation and protocol
registration, but cannot verify Windows toast display or read shortcut AUMID
properties. Run `app/notifications/build/tests.exe --registration` on Windows
for the complete registration checks. The registration fixture uses its own test
identity, protocol and shortcut; it does not replace the Client or Server registration.

Upgrades reuse the previous Inno installation directory, or the directory recorded
by the legacy NSIS uninstall entry. Setup verifies the packaged files, snapshots the existing program files and service
configuration, stops services and reconfigures their quoted executable paths in place. Both installers offer Manual (on demand) and Automatic (when Windows
starts) startup modes. Client Setup defaults the BigBrother Client backend to
Automatic and preselects **Start the client backend service now**. Clear the
checkbox to leave the backend stopped when setup finishes. This choice also
works with Manual startup. Subsequent installs remember the selected tasks.
A fresh Server Setup defaults to Manual. Upgrading a running server restarts it.

Client Setup also preselects **Start BigBrother Firewall automatically when Windows
starts**. Clearing this checkbox sets the firewall's Windows startup type to Manual.
The backend service starts the firewall on every backend start or restart with
either startup type. The firewall requires a running backend and stops when the
backend stops or crashes. If setup leaves the backend stopped, use
**Клиентская служба → Старт** or Windows Services to start both.
See [client backend architecture](CLIENT-BACKEND.md).
Clients with the old firewall-owned backend can migrate through the Updates tab
using the 2.2.1 transition release, or by running Client Setup directly.

For unattended installs, select the startup mode with `/TASKS="servicemanual"`
or `/TASKS="serviceautomatic"`. Include `firewallautomatic` to configure Automatic
Windows startup for the firewall and `startclientservice` to start the backend
immediately. To select all client defaults, use
`/TASKS="serviceautomatic,firewallautomatic,startclientservice"`.
Windows calls manual startup
[demand startup](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/sc-config).

To test the startup choices with a built Client Setup, run the installer
regression in an isolated Wine prefix:

```sh
BB_CLIENT_SETUP="dist/installers/BigBrother-$(cat VERSION)-Client-Setup.exe" \
  xvfb-run -a python3 -m unittest discover -s scripts/tests -p 'installer_service_startup_test.py'
```

Setup secures secret-storage permissions before configuring services. A failed
upgrade restores the previous binaries, SCM paths, startup modes and recorded
service states. An interrupted upgrade keeps its journal under
`%ProgramFiles%\BigBrother Setup Recovery\Client` (or `Server`).
Rerun the same Setup in the original installation directory to recover and retry.
Setup removes the legacy NSIS registration and uninstaller after service setup succeeds.

Client Setup removes the old unscoped inbound TCP and UDP rules by their legacy
properties. The server owns its program-scoped inbound rules and synchronizes them
with its configured port on startup. A co-installed client can be removed independently. On a clean disposable Windows VM,
run `scripts/tests/Test-SetupCoexistence.ps1 -ClientSetup <path> -ServerSetup <path>`
to check both install orders, legacy rule cleanup and independent uninstall. Both server rules
default to all Windows Firewall profiles, including on upgrade. Server Settings →
Network can disable Public-network access, retaining Private/Domain; this preference
is stored in the server database and applied on every service or console startup.
Save and restart the server to apply port/profile changes. UDP discovery remains
restricted to `LocalSubnet`. Uninstall
stops/removes the corresponding service and removes its firewall rules.
Server uninstall removes its `data` and `logs` directories, including server data
in `ProgramData\BigBrother\data` when that storage location is used. Client
uninstall removes `config`, `logs`, `client_sigkey.key`, and `whitelist.txt` from
its installation directory. Cleanup also runs during silent uninstall.

Inno Setup compiler and download documentation:
[downloads](https://jrsoftware.org/isdl.php),
[download verification](https://jrsoftware.org/isdl-verify.php), and
[compiler options](https://jrsoftware.org/ishelp/topic_compilercmdline.htm).

## Server TLS identity recovery and rotation

The server keeps its certificate and private key together in `data/tls` beside the private database. Back up this directory and the database with administrator-only access. New installations create and validate a complete pair before opening the database. If an established server loses an identity file or the pair fails validation, startup stops. Restore the entire original directory from a trusted backup to reconnect pinned clients.

For an intentional rotation, stop the BigBrother Server service and run `"BigBrother Server Daemon.exe" --prepare-tls-rotation` as administrator from the installed application. This stages a verified pair in `data/tls-next` and prints its SHA-256 fingerprint. A repeated command reuses that staged pair. When recovering from damaged identity files, first move the damaged directory to a private backup location so storage preparation can run.

1. Record the new fingerprint through a trusted channel. Retain the current identity directory by renaming it to a unique backup name inside the protected data directory.
2. Rename the entire `tls-next` directory to `tls`. Both rename operations take place on the same volume. If interrupted between them, complete the second rename or put the backup back at `tls`.
3. Start the server and verify the fingerprint in the server frontend. Approve the replacement pin on each client after checking it against the recorded fingerprint. To roll back, stop the service and restore the old directory and corresponding client pins.
