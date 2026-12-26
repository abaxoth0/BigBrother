# Building Windows installers on Linux

Install Wine with 64-bit Windows support, Python 3.11+, OpenSSL 3+, curl and coreutils. For a headless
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

To build both installers from revision-verified frontend outputs and a matching native payload:

```sh
python3 scripts/release.py frontends /path/to/payload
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
The server writes JSON records under `logs/server` beside its executable and
flushes its queue on shutdown and before a fatal exit.

All application binaries must be rebuilt for the version in `VERSION`. The compiler
checks their embedded product versions and rejects stale payloads. In Visual Studio
in the Windows VM, publish each frontend application with its **FolderProfile**
and the matching Debug or Release configuration. The profiles write directly to
`dist/{client,server}-frontend`. The shared MSBuild files read `VERSION`
automatically; no shell command or version edit in Visual Studio is needed.
See [VERSIONING.md](VERSIONING.md) for the release workflow.

The payload must contain:

- `BigBrother Process Monitor.exe`, `BigBrother Web Proxy.exe` and `BigBrother Web Proxy Worker.exe`
- `BigBrother Firewall.exe`, `BigBrother Firewall Worker.exe`, `WinDivert.dll`, and `WinDivert64.sys`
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

## Qualifying and promoting a release

Use a clean checkout with Python 3.11+, Go, MinGW, .NET 10, Wine, Xvfb and Inno Setup. Release packaging needs no beta binaries or historical archive. Run `python3 scripts/release.py portable` separately for development tests, including historical regression fixtures in a full checkout.

```sh
scripts/publish.sh Release
```

Release builds publish both self-contained WPF applications and the standalone BigBrother Installer application from the checked-out revision. The frontend build record includes the .NET SDK, configuration and SHA-256 of every application and required native DLL. To supply Windows-built frontends, run `py -3 scripts/release.py frontends <payload>` from the same revision on Windows and copy both frontend directories, `Installer` and `frontend-build.json` together. Build the native payload with `scripts/build.sh Release <payload>`, then run `scripts/build-installers.sh Release <payload> <output>`. Debug accepts the existing Visual Studio folder-publish outputs.

The build writes `SHA256SUMS` beside the installers. Publish that file as a separate asset on the corresponding GitHub release to enable [optional verification](CLIENT-UPDATES.md#optional-github-verification). Publish the exact qualified bytes. Rebuilding the same version produces different hashes.

The builder stages private payload files and compiles a fresh candidate beside the requested installer output directory. Its path is printed. The package and portable tests run against these exact bytes. `candidate.json` records hashes, tool versions, revision and results. The candidate contains the signed `BigBrother-<version>-Client-Update.bbupdate` publication, both Setup executables, the current Client Update and the current manifests. Copy only the `.bbupdate` to the updates share. The builder automatically creates a signing identity and installs the public key with both products. [Back up the private key](CLIENT-UPDATES.md#release-signatures) to keep future releases compatible. A failed build leaves the previously promoted directory usable. A candidate with passing Linux and Wine tests can be copied immediately to a test VM.

### Native Windows acceptance

Copy the complete candidate to an isolated native Windows VM. Check out the recorded source commit. Install Python 3.11+, Git, Go, .NET 10 and OpenSSL. Build the regression executables from the same commit using MinGW, or copy their build directories from a matching cross-build into the checkout. The required targets are client backend `regression-build`, firewall `test-build lifetime-test-build`, process monitor `debug test-build` and notifications `debug test-build`. Keep VM artifacts and logs outside the source tree or under ignored `build`.

```powershell
py -3 scripts/release.py windows-template C:\qa\candidate C:\qa\acceptance.json
```

Use a clean VM snapshot for each route. Record SCM binary paths, start modes and running states, the client pin and policy file hashes, and file ACLs before and after the operation. Capture credential file hashes and ACLs without logging secret contents. For each passing scenario in `acceptance.json`, set `status` to `passed` and point `evidence` to a nonempty log file relative to the JSON. Keep this record and evidence outside the candidate directory.

| Cases in the acceptance record | Pass criteria |
| --- | --- |
| services, interrupted-recovery, mixed-install | Verify service settings and active policy after a successful update, forced failure and repeated recovery. Install/uninstall both products in either order. The remaining product's services and scoped firewall rules still work. |
| ntfs, driver | Exercise actual owner/access checks as administrator and ordinary user, and representative allowed and blocked flows through WinDivert. |
| baseline-to-latest, standalone-update | Test the archived first stable client directly against the candidate over SMB and via the local picker. For the first baseline, qualify a signed forward test release. Verify identity, policy, key rotation, skipped migrations and a second update. |
| module-changes, update-rollback | Add and remove a companion, change its startup mode, verify persistence, then force a failed health check and verify restored files, settings and services. |
| rdp, notifications, offline-profiles | Check supervised processes through disconnect/reconnect of two sessions, visible notification delivery and registration cleanup after an offline profile is reloaded. |

Run the Windows suites in the test checkout with the privileges required by the native fixtures. The result binds the native environment and evidence hashes to the candidate hash.

```powershell
py -3 scripts/release.py windows C:\qa\candidate C:\qa\acceptance.json
```

Copy `windows.json` from the VM back to the original candidate. Promote locally on Linux with the candidate and output as sibling directories. On filesystems with atomic directory exchange, the prior installer set moves to a sibling `.bb-previous.*` directory. Review its original acceptance record before using it for rollback. The server publication and SMB copy are separate operator actions.

```sh
python3 scripts/release.py promote /path/to/.bb-candidate.NAME /path/to/installers
```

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
starts**. This setting controls the Enforcement service. Clearing it selects Manual.
The service runs the packet worker and supervises desktop process monitors.
Stopping the firewall in the client leaves the service and desktop workers running.
The backend service starts the firewall on every backend start or restart with
either startup type. The firewall requires a running backend and stops when the
backend stops or crashes. If setup leaves the backend stopped, use
**Клиентская служба → Старт** or Windows Services to start both.
See [client backend architecture](CLIENT-BACKEND.md).
Use fresh Setup installations for the first stable deployment.

Client Setup also offers two independent network policy choices. **Offline network filtering** defaults to preserving the configured preference. On a new installation filtering pauses until an authenticated server session exists. Choose **Continue network filtering while disconnected** for offline enforcement. The existing fallback whitelist setting determines which destinations are available offline. Use `/OFFLINEFILTERING=keep|pause|enforce` for unattended deployment.

**Website filtering** controls how the firewall handles sites on a shared IP address. Client Setup accepts `/WEBFILTERING=keep|direct|ip|proxy`.

| Mode | Behavior |
| --- | --- |
| `keep` (default) | Preserve an existing installation. Use direct filtering on a fresh installation. |
| `direct` | Check DNS, visible TLS SNI and plaintext HTTP Host across browsers and standalone apps without a local certificate or browser configuration. |
| `ip` | Use IP and port rules alone. A grant can cover unrelated sites on the same address. |
| `proxy` | Enable the managed HTTPS proxy and trust its local certificate authority. |

Selecting `direct` or `ip` removes managed proxy settings and trust. The older switches `/WEBPROXY=enable` and `/WEBPROXY=disable` select `proxy` and `direct`, respectively. Use only one switch. Changing the website mode does not itself activate network filtering. [Direct filtering limits](CLIENT-BACKEND.md#direct-web-hostname-inspection) include encrypted names, HTTP/2 connection reuse and unsupported HTTP methods. This mode denies HTTP/3 for hostname rules.

**Managed HTTPS filtering** enables per-site HTTP and HTTPS policy on shared IPv4 addresses. Setup creates a unique local certificate authority under the protected client configuration directory, trusts its public certificate in the local machine root store, starts **BigBrother Web Proxy**, and sets Edge and Chrome machine proxy policies to `127.0.0.1:28194`. Setup reports conflicting enterprise proxy policies. Manually configure Firefox, Opera, Yandex Browser and other compatible applications to use the same explicit HTTP proxy and the machine trust store. The Edge policy uses the documented fixed-server configuration. [Microsoft Edge proxy policy](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-browser-policies/proxysettings)

For each HTTPS tunnel, the proxy generates a short-lived certificate and signs its OCSP status with the existing local certificate authority. Clients that request OCSP stapling receive the signed status in the TLS handshake. The status expires with the certificate, within 24 hours. An update keeps the machine's existing trust settings.

The proxy verifies the upstream certificate and checks the requested authority against the firewall rules for the resolved IPv4 address and destination port. HTTPS connections terminate locally. The proxy handles HTTP/1.1 and does not record page contents. Applications requiring certificate pinning, client certificates, WebSockets or raw CONNECT tunnels need a separate deployment decision. With filtering active, direct web connections and IPv6 are blocked in managed mode. If policy cannot be read, the proxy denies the request. Republish proxy settings after coordinating with any enterprise GPO. To disable the feature, use `/WEBPROXY=disable` in Client Setup. Disable and uninstall revoke the local root trust and remove browser policies installed by Setup. Each PC needs its own CA. Keep its private configuration protected when making backups.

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

## Server operators

Starting with 3.0.9, run **Server Setup** once as an administrator to install the frontend and backend together. On **Server operators**, specify the Windows user who will manage BigBrother. On the first interactive installation the suggested account is the one running Setup. Replace it if you entered a different administrator's credentials for UAC. Use a local username or `DOMAIN\user`. Leave the field empty to keep current membership. For unattended installation pass `/OPERATOR="DOMAIN\user"`. Silent Setup adds nobody unless you specify the account.

New members must sign out of Windows and sign back in before opening **BigBrother Server** normally. Elevated administrators retain access. The client frontend, installation, upgrades and removal still require elevation. An administrator can add or remove users later in **Computer Management → Local Users and Groups → Groups → BigBrother Operators**. End the affected user's Windows sessions when revoking access.

Only assign trusted operators. Every process running as an operator can manage clients and policies, publish signed updates, change the server's GitHub verification preference, read server logs and start, stop or restart the server. Operators need separate write access to the publication share. Membership grants no service configuration rights or direct access to the private database and TLS key. The backend keeps its Windows service identity.

Setup records the local group's SID. Repairs preserve membership and refuse to adopt an unrelated group of the same name. Uninstall removes the group that Setup created. Use the group exclusively for BigBrother.

### Test standard user access

On a disposable Windows VM, install Server Setup and leave the service stopped. From an elevated PowerShell prompt in the repository, run the following checks. The script creates two temporary standard accounts, exercises service control, the management connection, event subscription, log access, publication settings and GUI launch, then checks that an unrelated user cannot stop the service or connect. It restores the original verification preference and removes the test accounts.

```powershell
dotnet publish app/server/frontend.tests -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o build\operator-tests
.\scripts\tests\Test-ServerOperators.ps1 -TestExecutable .\build\operator-tests\BigBrother.Server.Connectivity.Tests.exe
```

## Server TLS identity recovery and rotation

The server keeps its certificate and private key together in `data/tls` beside the private database. Back up this directory and the database with administrator-only access. New installations create and validate a complete pair before opening the database. If an established server loses an identity file or the pair fails validation, startup stops. Restore the entire original directory from a trusted backup to reconnect pinned clients.

For an intentional rotation, stop the BigBrother Server service and run `"BigBrother Server Daemon.exe" --prepare-tls-rotation` as administrator from the installed application. This stages a verified pair in `data/tls-next` and prints its SHA-256 fingerprint. A repeated command reuses that staged pair. When recovering from damaged identity files, first move the damaged directory to a private backup location so storage preparation can run.

1. Record the new fingerprint through a trusted channel. Retain the current identity directory by renaming it to a unique backup name inside the protected data directory.
2. Rename the entire `tls-next` directory to `tls`. Both rename operations take place on the same volume. If interrupted between them, complete the second rename or put the backup back at `tls`.
3. Start the server and verify the fingerprint in the server frontend. Approve the replacement pin on each client after checking it against the recorded fingerprint. To roll back, stop the service and restore the old directory and corresponding client pins.
