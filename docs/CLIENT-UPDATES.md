# Client updates and BigBrother Installer

## Stable deployment

3.0.7 is the first candidate with the standalone BigBrother Installer. Deploy the chosen stable server and client with full Setup once. Earlier beta installations are outside this update contract. Archive the actual first stable installers, checksums and a Windows VM snapshot with a registered client. Every subsequent release must upgrade that installation directly, including migrations from skipped releases.

Administrators can use the client's **Обновления** tab, opt in to automatic installation, or open **BigBrother Installer** from Start and select a local signed `.bbupdate`. The local option works without the GUI, discovery, SMB publication or a running backend. It still needs a working copy of BigBrother Installer, a trusted release key and local elevation. The current release checks backend health before committing an upgrade.

## Update handoff

The installed copy of BigBrother Installer runs from a private transaction folder. It checks the local signing key, metadata, version, administrator approval and package bytes. The currently installed updater never needs to parse a future component plan. A signed release contains executable code that runs with administrator or SYSTEM privileges. Keep signing keys separate from the publication server. No script, executable path or command from the server is accepted as installation logic.

Keep the following interfaces compatible with the baseline.

* Use a single format-3 bundle and the authenticated `GET_CLIENT_UPDATE_V2` response. The versioned EXE currently has a 1 GiB transfer limit. Keep update metadata below 128 KiB and its reference without notes below 8 KiB.
* Support `/EXTRACTONLY=1 /PAYLOADFORMAT=2 /DIR="<private payload>"`. Include the self-contained `Installer/BigBrother Installer.exe` there. The old bootstrapper checks the private ACL and records the engine hash before dispatch.
* Accept `--execute-v1 <work-directory>` from the private copy. Keep the initial transaction fields in `UpdateTransaction` readable, including the install path, package, source version, parent PID, approval and engine hash. Keep the recovery phases and journal discoverable by the previous version. Report progress on standard output as UTF-8 lines. On failure, send the complete error on one final line because installed launchers display only that line. Exit with 0 on success, 3010 when a restart is needed, or another code on failure.
* The incoming engine owns plan parsing, migrations, service operations, health checks and recovery. Retain readers for previously installed inventories. Record reversible changes before mutating state. Expand the backup and recovery code when adding state outside the installation directory. A future change to core service names, layout, driver handling or backend protocol needs a matching migration in the incoming engine.
* Keep the installer entry point, installed version marker and release trust usable after every upgrade. Preserve the original enrollment, preferences and automatic update policy. A new engine can add operations without requiring a prior update to teach the old installer those operations.

The normal GUI submits approved metadata through `INSTALL_CLIENT_UPDATE`. Its preparation worker gets authorization through `GET_APPROVED_UPDATE` and rechecks the publication. The worker exits if its original backend stops. BigBrother Installer takes over before services stop. Use local fixed disks for the installation and staging areas. Junctions and symbolic links are rejected.

## Build and publish

Build a release candidate from a clean checkout. Qualify its exact bytes before publication. See [release packaging](INSTALLERS.md#qualifying-and-promoting-a-release).

```sh
scripts/publish.sh Release /path/to/payload
```

The package version comes from repository `VERSION`. Every
application must be rebuilt with that version. Visual Studio Build and Publish
read it automatically, including when building the frontends in a Windows VM.
See [VERSIONING.md](VERSIONING.md).

Release notes use the matching CHANGELOG.md release, or `Unreleased` when
that release is absent. The optional fourth argument selects another changelog file:

```sh
scripts/build-installers.sh Release /path/to/payload /path/to/output /path/to/CHANGELOG.md
```

Added, Removed, Changed, Fixed, Deprecated and Security bullets become structured
`release_notes` in the JSON manifest. Wrapped lines and nested bullets are
preserved; common inline Markdown is converted to plain text. The server retains
these notes when publishing, and the client displays translated section headings.
Older manifests without notes still work and show that no description was supplied.

## Publish one file

1. Upgrade the server using **Server Setup** from the same release as the client package. For future updates, keep using the same signing identity on the build machine.
2. Copy only `BigBrother-3.0.9-Client-Update.bbupdate` (or the corresponding newer file) to the shared updates folder. Allow the publisher to create a directory and files there. Give client accounts read access only.
3. In **Настройки → Обновления → Обновления клиентов**, click **Обзор…**, select the `.bbupdate` file and click **Опубликовать**. Existing signed sets of EXEs, manifests and signatures are available through the legacy file filter.

The bundle includes the current update, release notes and signatures. The server frontend checks the signed index and executable, then publishes the verified executable in a `BB-<hash>` directory beside the selected file. Allow space for both the bundle and the extracted executable. Keep this directory readable while clients use the release. Reusing an intact directory requires only read access. If its contents are damaged, publish the original bundle in a fresh shared directory. A failed import leaves the previous server publication in effect.

The frontend converts mapped drives to UNC paths. For example, a file under `Y:\release` may resolve to `\\fileserver\updates\release`. Even on the file server, use the shared path. The server service stores the publication and checks its signatures without opening the share. Each client receives the reference for its own updater over pinned TLS and downloads only that executable. The administrator can withdraw all routes with **Убрать обновление**. This leaves shared files intact so an administrator can clean up older directories after outstanding downloads finish.

## Optional GitHub verification

Publish `SHA256SUMS` from the same installer output directory as a separate public release asset on `abaxoth0/BigBrother`. Use the exact tag `v<version>` or `v<version>-beta`. Publish the file unchanged. It contains one lowercase SHA-256 digest, two spaces and the canonical filename per line, including the update EXEs distributed inside the bundle. The shared folder still needs only the single `.bbupdate` file.

Three independent options are off by default.

* In either Setup wizard, **Verify this installer against GitHub SHA256SUMS** checks the running installer before modifying the installation. Silent deployments can select `/MERGETASKS="verifygithub"`. This choice does not enable future checks.
* In **Server → Settings → Updates**, select **Сверять SHA-256 с GitHub перед публикацией** to check the signed bundle and its executable before staging them. The legacy EXE picker checks each published executable.
* In **Client → Updates**, select **Сверять SHA-256 обновлений с GitHub перед установкой** for both manual and automatic installations. The client fetches the exact release's SHA256SUMS directly from GitHub, following the asset redirects. It compares the published hash to the signed package metadata before downloading the EXE. Filtering stays active. The client checks the downloaded bytes and signature again before execution. The scheduled worker needs HTTPS access as the machine account.

If GitHub or the download host is unreachable, manual installation asks the local administrator whether to skip the GitHub check for this one attempt. **Нет** (default), Escape or closing the dialog cancels before the download and keeps the update available for retry. **Да** proceeds with the signed package only. Someone able to block GitHub can trigger this warning. Cancel unless you can independently confirm the release. Nothing changes in the saved preference. Unattended updates defer to the next scheduled check without recording a failed install attempt. Setup and server publication still stop when their enabled checks cannot reach GitHub.

The two app preferences take effect immediately and are stored separately per machine. All checks use the package version, even if GitHub has a newer release. Only a 404 for the stable tag's asset allows trying the beta tag. A missing release asset, malformed or conflicting entries, TLS certificate errors and checksum mismatches stop verification without offering a one-time exception. Keep verification off for local builds or private releases without public assets. The normal release signatures remain mandatory. Setup's self-check runs after launching Setup. Independently verify the executable before running it when its origin is uncertain.

## Release signatures

The installer build creates a private 3072-bit RSA signing key on first use and reuses it on later builds. Only the public key, `release-public.pem`, ships in Client Setup, Server Setup and the client update inventory. No registry editing or additional certificate installation is required for new deployments. The updater checks the signature using its existing installation before executing the package.

**Build maintainers** should securely back up `${XDG_DATA_HOME:-$HOME/.local/share}/bigbrother/release-signing/private.pem`. It is an unencrypted private file accessible to the build account. Keep it off the share and publishing server. Restore this identity when moving builds to another machine. Debug builds have a separate identity. To reuse a pre-existing release identity, set `BB_RELEASE_KEY` to the path of its private PEM file before running the Release build. The file must be private to the build account. An encrypted key may prompt for its passphrase. Losing the signing identity requires trusted Setup installs to change the publisher on existing machines.

**Planned rotation.** Set `BB_RELEASE_KEY` to the new key and `BB_PREVIOUS_RELEASE_KEYS` to the previous private key paths separated by the host path separator (a colon on Linux). The builder supports up to four distinct signers in total and 4096 characters per signature list. Keep signing future releases with every key still pinned on supported machines, including machines skipping the rotation release. An unplanned key loss or compromise requires an independently trusted recovery channel. Existing administrator overrides at `HKLM\SOFTWARE\BigBrother\Updates\ReleasePublicKey` retain precedence.

Both `release.json` and the executable reference carry signatures. The reference binds version, file name, size and SHA-256. Each verifier requires a signature from its own locally trusted key. Before changing files the current engine also checks that the public key in the signed payload verifies the same executable. Rollback restores the prior key. Only the `.bbupdate` file is needed for publication.

## Network access

The [server operator](INSTALLERS.md#server-operators) runs the frontend under their own Windows account.
Grant that account read and write access to the publication share. The client frontend
still runs elevated, so Explorer mappings may be unavailable there.
The server can resolve active mappings and the current account's saved
drive mappings without changing UAC policies or remapping drive letters. Saved
UNC locations also appear in the file picker's shortcuts. Use **Сетевая папка…**
if the file picker cannot access the share: select a saved UNC location or enter
`\\fileserver\updates`, then open the folder and select the `.bbupdate` file. Nonpersistent
mappings from another logon session, and mappings belonging to another user,
must be entered as UNC paths manually. Republish existing drive-letter update
references to convert them to UNC.

The server first reads the share using its existing credentials. On an access or
login failure, the frontend opens a themed credential dialog for that share.
Enter a username (optionally `DOMAIN\user`) and password; authentication errors
remain in the dialog for correction, and Cancel closes it without retrying the read.
After a successful connection the frontend retries the read once. The client does
the same when opening the package for an explicitly requested installation. Accessible shares do not cause prompts;
startup and checking update metadata do not connect to SMB shares. Credentials
are passed to Windows for the connection and are never included in update metadata
or application settings; the password field is cleared when the dialog closes.
Existing SMB connections are not disconnected automatically; Windows
error 1219 indicates a conflicting account connection that must be resolved by
the administrator. Network reachability and share/file permissions still apply;
offline shares and missing files are reported without authentication loops.

## Automatic installation (opt-in)

In the installed client's **Обновления** tab, approve the UNC **directory** that contains the published bundles and click **Включить**. An administrator can also use existing device management to invoke the installed application once per PC with these arguments.

```text
"BigBrother Client.exe" --enable-managed-updates "\\fileserver\updates"
"BigBrother Client.exe" --disable-managed-updates
```

Use a protected installation under Program Files. Grant the machine accounts read access at both the SMB and NTFS layers. A mapped drive or a user's saved password cannot be used by the scheduled task. Workgroup PCs without machine access can continue using interactive installation. Publish the usual single file on the server. Every opted-in PC with access to that directory can install that release without further confirmation. Test in a separate directory before publishing to the whole group.

The visible **BigBrother Client Updates** scheduled task runs BigBrother Installer under SYSTEM every 30 minutes and two minutes after boot. It contacts the existing local backend, verifies the installed release key and only reads an exact `BB-<24 lowercase hex digits>\BigBrother-<version>-Client-Update.exe` path under the approved directory. No credentials or commands are taken from the update plan. A stopped backend or inaccessible share delays installation. The Updates tab refreshes the scheduled result every two seconds while visible. Refreshing preserves an edited folder path. Once an installation attempt starts, the task will not repeatedly apply the same failed package. After investigating, retry manually or re-enable automation.

## Component changes

**BigBrother Installer** applies each selected change locally. The website filtering, offline filtering and notification controls use the running backend. If settings are unavailable, start the backend and click **Обновить** to reload them. Local update selection remains available. Choosing **По имени и IP** or **Только по IP** prompts to restart a running firewall. A stopped firewall reads the choice on its next start. Use [full Client Setup](INSTALLERS.md) to enable or remove the managed HTTPS proxy and its certificate trust. Companion service choices come from the installed plan and only appear when that plan declares services. This release ships no extra companion services. The firewall and backend are required in this version.

Declare optional service IDs in both `services` and `optionalServices`. An optional service starts unregistered. Automatic mode installs and starts it. Manual mode installs it stopped. Removing it unregisters the service and retains the signed binary for local reinstallation. Updates preserve absence, startup mode and running state. Services outside the optional subset are required. A failed change attempts to restore the previous registration and state.

Both Setup and update package `installer/client-components.json` with the client. Keep `format` at 1. Declare each new binary in `installer/client-payload-files.iss` and stage it in the build payload. For example, an optional companion named `Reports` uses `Components/Reports.exe`, service name `BigBrother Component Reports`, a dedicated process and the LocalService account. The EXE must implement that Windows service. Example for a future release:

```json
{
  "format": 1,
  "services": ["Reports"],
  "optionalServices": ["Reports"],
  "migrations": [
    {"version": "3.1.0", "operation": "rename", "section": "reports", "key": "days", "target": "retention_days"},
    {"version": "3.1.0", "operation": "default", "section": "reports", "key": "retention_days", "value": "7"}
  ]
}
```

Removing a companion from the plan retires its service. Remove its EXE from the file inventory as well to retire the file. The updater verifies ownership before changing services. It rejects conflicting names, modified service binaries and unexpected registrations. It restores recorded companion registrations and running states during rollback. Core client, firewall and optional proxy retain their own startup rules. The updater requests graceful closure for EXEs from both inventories by full path. Background applications should exit when their supervising service stops. A process that refuses to exit blocks replacement.

Keep migrations in increasing release order, including earlier steps needed for skipped versions. The updater applies operations newer than the installed release through the incoming version once during installation. In `config/config.ini`, use `set` to assign, `default` to add missing values, `rename` with `target` or `remove`. Names are restricted to simple identifiers and new values to printable ASCII. Ambiguous sections, conflicting renames, unsupported operations and edits to protected keys fail the update. This is a data format without script execution. Other formats and new transformations require reviewed application code. The journal covers the original configuration.

## Installation and recovery

Open the client's **Обновления** tab and click **Проверить обновления**. This
loads metadata and release notes without copying or executing the shared package.
The tab shows installed/available versions and the selected changelog sections.
Click **Установить обновление** to copy and install the reviewed package. The
client rechecks the offer before requesting approval and again before copying.
If the server changed or withdrew the package, the client stays open for a new check.
Check the server address and registration if prompted. An unreachable server or a rejected request is reported separately. Automatic installation is off by default.
Recovery of an already interrupted installation runs before the normal frontend
opens and does not require a running backend, so a damaged backend cannot prevent rollback.

A manual update runs with required administrator rights and an explicit `runas`
launch. Windows may reuse elevation when the launching GUI is already elevated.
No SYSTEM service launches an installer to bypass user elevation.

The client copies the package into a unique directory below
`%ProgramData%\BigBrotherClientUpdates`, verifies its size and SHA-256, and runs
a private copy of BigBrother Installer. Protected DACLs and
Administrators ownership restrict staged packages, runners, journals and backups
to SYSTEM/Administrators. Insecure pre-existing staging paths are rejected.
The package runs with a protected local temporary directory and cannot reboot
the machine automatically.

### Controller migration

The incoming release supplies the engine for this migration. The existing signed
inventory format supports adding workers and replacing the service images in
place. The Windows service names, executable paths, startup types and managed
HTTPS selection stay unchanged. No companion service declarations are needed.
Publish a newer signed version through the normal update channel. Same-version
packages do not trigger an upgrade.

Before stopping services the engine checks that all three service images and
all three worker images are present. For the previous layout it reads firewall
state from SCM. On a supervised installation it queries `GET_FIREWALL_REQUESTED`
from the running backend. If that request fails the update stops before replacement.
A stopped backend does not require IPC. A worker restart in progress keeps the
original request to run.

The engine stops the optional Infrastructure service, Control Center and
Enforcement, closes remaining installed applications and backs up the entire installation,
including configuration, identity keys and whitelist. Backups are flushed and
hashed before the journal permits any replacement. It saves file/directory
permissions, ownership, attributes and last-write times. Unchanged files, including unchanged driver files, are left in place. Changed
installed files are replaced through local temporary files. Original security is applied before
publishing each replacement. New executables receive local read/execute rights.
The service must restart and its daemon must answer the local status request
before the update is marked complete. Its previous running/stopped state is
preserved. For a running backend with a stopped firewall, the updater passes
`--firewall-stopped` for that start only. Enforcement runs while the packet worker
stays stopped. The engine checks the worker request, the live firewall status
and controller state. Rollback uses the restored inventory to select the matching
startup arguments and SCM checks for the old layout.

On failure, the updater verifies the full backup, restores the old files and
configuration, removes files created by the failed version, restores security,
and returns the service to its previous state. When an update triggers rollback,
the installer dialog and scheduled update status show the cause and the rollback
result. If recovery remains pending, they include the recovery error and backup
path. The updater never retries a failed package in the background. Retrying
requires another explicit check and installation action.

### Recovering an interrupted inventory update

Journals survive termination/reboot. The next launch of the client or BigBrother Installer starts the retained
runner to finish recovery. If the installed GUI cannot start, run the retained
copy from an elevated PowerShell session, substituting the transaction ID:

```powershell
$work = "$env:ProgramData\BigBrotherClientUpdates\<transaction-id>"
& "$work\runner\BigBrother Installer.exe" --apply-update $work
```

The installer keeps journals and diagnostic logs. After a completed installation or a
successful rollback it removes the staged package, extraction files and backup.
The next client or installer launch retries cleanup of older finished transactions
for the same installation, including runners still in use during the first pass.
For failed attempts with no snapshot it retains any backup. It leaves failed
transactions with snapshots, pending recovery and pending driver restarts alone.
Keep these files until recovery finishes. Disk or permission failures can prevent
automatic recovery.

## Validation

```sh
python3 -m unittest discover -s scripts/tests -p '*_test.py'
dotnet run --project app/client/updates.tests/BigBrother.Client.Updates.Tests.csproj
cd app/server/backend
go test ./...
```

The parser and portable tests exercise release selection, structured Unicode
notes, explicit checks without installation, stale-state rejection, partial
replacement, configuration changes, repeated recovery, damaged backup rejection,
metadata, unsafe paths, UNC publication with different server/client drive letters,
and credential retry/cancellation without prompts on successful reads. Windows
RPC tests also cover publication permissions, authentication, invalid metadata,
write failure and withdrawal. The installer can be compiled and extraction tested
under Wine. Real Windows validation is still needed for UAC, DACL enforcement,
mapped drives, locked files, service restart/rollback, interruption and WinDivert
driver replacement. A changed WinDivert64.sys is staged on the installation volume. After service checks, the updater records `awaiting-reboot` and queues the replacement with Windows. It never forces a restart. The next launch or scheduled check after a full restart compares the installed driver against the expected SHA-256 and checks services before completing the journal. A failed rename triggers restoration. Until then, do not remove the staged file or run Setup. Driver packages still need native Windows testing with the actual driver loaded.

## Package file inventory

Full Client Setup and the client update package use the same file declarations in
`installer/client-payload-files.iss`. Add a component there so both installation
paths deploy it. The compiler calculates each file’s SHA-256 from the build
payload. A client that requests `/PAYLOADFORMAT=2` receives those hashes in
`client-payload-v2.txt` inside the extracted, hash-verified package. Each line
contains the SHA-256, a tab and the relative installed path with slash separators.

The updater verifies the package version marker and every inventory entry before
stopping services. Packages can add or retire components between any two inventory
releases, including resources with new names, extensions and directories.
The updater reserves the installation’s configuration, identity, whitelist,
data, logs, uninstaller and update working files. The installed inventory
identifies files eligible for retirement by their original hashes. Unmanaged
files, retired files without a known original hash, and locally modified retired
components are preserved. A verified backup covers additions, replacements,
retirements and the installed inventory for rollback.

The current engine rejects transitions between a file and directory at the same path. Choose a new path or implement and test a reversible migration in the next engine.
