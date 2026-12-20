# Client updates from a shared directory

For a manual installation the client frontend submits approved metadata to INSTALL_CLIENT_UPDATE. The
backend launches a preparation worker in that user's session. The worker gets
its approval through GET_APPROVED_UPDATE and rechecks the server publication
before downloading. It exits if its original backend stops. The separately
staged replacement executor can run while the backend is stopped and preserves
both backend and firewall running states. It verifies those states after install
and rollback, including a running backend with a manually stopped firewall.

An inventory update can add or retire files. If a new file needs to replace an
existing directory, or needs a directory at an existing file path, choose a new
component path or deliver the change with full Client Setup. Release packaging
checks the shipped 3.0.1 layout, and the executor checks the local installation
before stopping the services. A pending rollback retries from its saved journal.

The server frontend prepares the executable files on an existing shared folder.
The server service advertises their locations to clients. The source can be a UNC path or a
mapped drive, for example `Z:\shared\BigBrother-3.0.4-Client-Update.bbupdate`. The UNC path must resolve on every target client. Clients only execute their verified local
copies. UNC paths, mapped network drives, junctions and symbolic links are
rejected for the installation and local staging locations.

## Upgrade paths

Install the new server backend and frontend first. Publish the desired release once.
On the client, open **Обновления**, check and install the version offered. If the
first update is a transition release, reopen the client, check again and install
the target release. Both installations require the usual explicit approval.

| Installed client | What the server offers |
| --- | --- |
| Shipped 2.1.0, 2.1.1 or 2.2.0 | 2.2.1, a transition release with the same 12-file payload and firewall-owned service. Its Updates tab then installs the selected full Client Setup, including new files and service definitions. |
| 2.2.1 transition release | The selected release's Client Setup. The client verifies the approved local copy and starts it in the existing installation directory. |
| 3.0.0 with the process monitor | 3.0.1, which has the expected 13 files. For a later target, check again from 3.0.1. |
| 3.0.1 or later | The selected release, including package-owned files introduced since the installed version. |
| Releases predating the Updates tab | Run the selected Client Setup over the existing installation, interactively or through the usual Windows software deployment tool. |

A stock 2.2.0 client checking an old single-package publication of 3.0.0 can
report “The update payload is incomplete or contains unexpected files”.
It recognizes 12 files and the process monitor is the thirteenth. That check
runs before service shutdown or file replacement. Upgrade the server and publish
the release set described below. For other payload errors, the failed transaction's
`%ProgramData%\BigBrotherClientUpdates\<transaction-id>\extract.log` and
`payload` directory record the extraction.

## Build and publish

Build a release candidate with the verified historical archive and matching frontend provenance. Qualify its exact bytes before selecting the release in the server frontend. [Release packaging](INSTALLERS.md#qualifying-and-promoting-a-release)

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
2. Copy only `BigBrother-3.0.4-Client-Update.bbupdate` (or the corresponding newer file) to the shared updates folder. Allow the publisher to create a directory and files there. Give client accounts read access only.
3. In **Настройки → Обновления → Обновления клиентов**, click **Обзор…**, select the `.bbupdate` file and click **Опубликовать**. Existing signed sets of EXEs, manifests and signatures are available through the legacy file filter.

The build includes the current update, Client Setup, both transition updates, release notes and signatures in one file. The server frontend checks the signed index and every executable, then publishes the four verified executables in a `BB-<hash>` directory beside the selected file. Allow space for both the bundle and the extracted executables. Keep this directory readable while clients use the release. Reusing an intact directory requires only read access. If its contents are damaged, publish the original bundle in a fresh shared directory. A failed import leaves the previous server publication in effect.

The frontend converts mapped drives to UNC paths. For example, a file under `Y:\release` may resolve to `\\fileserver\updates\release`. Even on the file server, use the shared path. The server service stores the publication and checks its signatures without opening the share. Each client receives the reference for its own updater over pinned TLS and downloads only that executable. The administrator can withdraw all routes with **Убрать обновление**. This leaves shared files intact so an administrator can clean up older directories after outstanding downloads finish.

## Optional GitHub verification

Publish `SHA256SUMS` from the same installer output directory as a separate public release asset on `abaxoth0/BigBrother`. Use the exact tag `v<version>` or `v<version>-beta`. Publish the file unchanged. It contains one lowercase SHA-256 digest, two spaces and the canonical filename per line, including the update EXEs distributed inside the bundle. The shared folder still needs only the single `.bbupdate` file.

Three independent options are off by default.

* In either Setup wizard, **Verify this installer against GitHub SHA256SUMS** checks the running installer before modifying the installation. Silent deployments can select `/MERGETASKS="verifygithub"`. This choice does not enable future checks.
* In **Server → Settings → Updates**, enable SHA-256 verification to check the signed bundle and its four packages before staging them. The legacy EXE picker checks each published executable.
* In **Client → Updates**, enable verification for both manual and automatic installations. The client fetches the exact release's SHA256SUMS directly from GitHub, following the asset redirects. It compares the published hash to the signed package metadata before downloading the EXE. Filtering stays active. The client checks the downloaded bytes and signature again before execution. The scheduled worker needs HTTPS access as the machine account.

Starting with the **installed client 3.0.6**, if GitHub or the download host is unreachable, manual installation asks the local administrator whether to skip the GitHub check for this one attempt. **Нет** (default), Escape or closing the dialog cancels before the download and keeps the update available for retry. **Да** proceeds with the signed package only. Someone able to block GitHub can trigger this warning. Cancel unless you can independently confirm the release. Nothing changes in the saved preference. Unattended updates defer to the next scheduled check without recording a failed install attempt. Setup and server publication still stop when their enabled checks cannot reach GitHub.

The two app preferences take effect immediately and are stored separately per machine. All checks use the package version, even if GitHub has a newer release. Only a 404 for the stable tag's asset allows trying the beta tag. A missing release asset, malformed or conflicting entries, TLS certificate errors and checksum mismatches stop verification without offering a one-time exception. Keep verification off for local builds or private releases without public assets. The normal release signatures remain mandatory. Setup's self-check runs after launching Setup. Independently verify the executable before running it when its origin is uncertain.

## Release signatures

The installer build creates a private 3072-bit RSA signing key on first use and reuses it on later builds. Only the public key, `release-public.pem`, ships in Client Setup, Server Setup and the client update inventory. No registry editing or additional certificate installation is required for new deployments. The updater checks the signature using its existing installation before executing the package.

**Build maintainers** should securely back up `${XDG_DATA_HOME:-$HOME/.local/share}/bigbrother/release-signing/private.pem`. It is an unencrypted private file accessible to the build account. Keep it off the share and publishing server. Restore this identity when moving builds to another machine. Debug builds have a separate identity. To reuse a pre-existing release identity, set `BB_RELEASE_KEY` to the path of its private PEM file before running the Release build. The file must be private to the build account. An encrypted key may prompt for its passphrase. Losing the signing identity requires trusted Setup installs to change the publisher on existing machines.

**Upgrades from previous builds.** Existing administrator overrides at `HKLM\SOFTWARE\BigBrother\Updates\ReleasePublicKey` (64-bit view) retain precedence. Use the matching signing identity. An invalid override blocks verification. A client that already requires a signature but has no trusted key cannot authenticate its first update. Run the new Client Setup over that installation once. Clients predating signature verification can follow the normal upgrade paths above. Republish unsigned releases as signed bundles. Use a higher version than the installed client.

The builder checks both historical packages against the verified archive before signing. The bundle contains a signed `release.json` index and a separate signature for each executable binding its version, name, size and SHA-256. The server frontend verifies the index, all signatures and the file contents. The server backend verifies each executable reference when publishing and when advertising an update. The qualification directory retains its original executables and manifests for compatibility tests and historical archives. Only the `.bbupdate` file needs to be copied for publication.

## Network access

Both frontends run elevated, so a drive mapped in Explorer may be invisible to
them. The server can resolve active mappings and the current account's saved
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

## Automatic installation (opt-in from 3.0.5)

The first upgrade to 3.0.5 uses the usual update flow. An older updater only copies the new files. Deploy 3.0.5 before introducing service or configuration changes in later releases. Clients that skip this prerequisite need an intermediate release.

In the installed client's **Обновления** tab, approve the UNC **directory** that contains the published bundles and click **Включить**. An administrator can also use existing device management to invoke the installed application once per PC with these arguments.

```text
"BigBrother Client.exe" --enable-managed-updates "\\fileserver\updates"
"BigBrother Client.exe" --disable-managed-updates
```

Use a protected installation under Program Files. Grant the machine accounts read access at both the SMB and NTFS layers. A mapped drive or a user's saved password cannot be used by the scheduled task. Workgroup PCs without machine access can continue using interactive installation. Publish the usual single file on the server. Every opted-in PC with access to that directory can install that release without further confirmation. Test in a separate directory before publishing to the whole group.

The visible **BigBrother Client Updates** scheduled task runs under SYSTEM every 30 minutes and two minutes after boot. It contacts the existing local backend, verifies the installed release key and only reads an exact `BB-<24 lowercase hex digits>\BigBrother-<version>-Client-Update.exe` path under the approved directory. No credentials or commands are taken from the update plan. A stopped backend or inaccessible share delays installation. The client records its latest automatic status under the Updates tab. Once an installation attempt starts, the task will not repeatedly apply the same failed package. After investigating, retry manually or re-enable automation. Disable automatic installation before uninstalling with an older uninstaller.

## Component changes

Both Setup and update package `installer/client-components.json` with the client. Keep `format` at 1. Declare each new binary in `installer/client-payload-files.iss` and stage it in the build payload. For example, an optional companion named `Reports` uses `Components/Reports.exe`, service name `BigBrother Component Reports`, a dedicated process and the LocalService account. The EXE must implement that Windows service. Example for a future release:

```json
{
  "format": 1,
  "services": ["Reports"],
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
client rechecks its version, hash, size and location before copying; if the server
changed the package, check again to review the current release. Automatic installation is off by default.
Recovery of an already interrupted installation runs before the normal frontend
opens and does not require a running backend, so a damaged backend cannot prevent rollback.

A manual update runs with required administrator rights and an explicit `runas`
launch. Windows may reuse elevation when the launching GUI is already elevated.
No SYSTEM service launches an installer to bypass user elevation.

The client copies the package into a unique directory below
`%ProgramData%\BigBrotherClientUpdates`, verifies its size and SHA-256, and runs
an independent copy of the frontend as the updater. Protected DACLs and
Administrators ownership restrict staged packages, runners, journals and backups
to SYSTEM/Administrators. Insecure pre-existing staging paths are rejected.
The package runs with a protected local temporary directory and cannot reboot
the machine automatically.

After extraction and payload validation, the updater closes installed client
processes, stops the backend and firewall services, and the optional managed web proxy, and backs up the entire installation,
including configuration, identity keys and whitelist. Backups are flushed and
hashed before the journal permits any replacement. It saves file/directory
permissions, ownership, attributes and last-write times. Unchanged files, including unchanged driver files, are left in place. Changed
installed files are replaced through local temporary files; original security is applied before
publishing each replacement. New executables receive local read/execute rights.
The service must restart and its daemon must answer the local status request
before the update is marked complete. Its previous running/stopped state is
preserved.

On failure, the updater verifies the full backup, restores the old files and
configuration, removes files created by the failed version, restores security,
and returns the service to its previous state. Retrying requires another
explicit check and installation action; failed packages are never retried in
the background.

### Repairing a client stuck on 2.2.1 or 3.0.1

If 2.2.1 opens the updater on every launch, close its progress window once the
attempt finishes. The bridge retries the local Setup recorded in its journal,
even after a new package has been published. A 3.0.1 client can also return to
its old version if its backend stops the staged updater during replacement.

On either machine, run **BigBrother-3.0.3-Client-Setup.exe** (or later) directly
as administrator and select the existing installation directory. Match the desired
backend and firewall startup settings in Setup. Leave the existing installation
and its transaction backups in place. Setup retains registration, configuration
and whitelist, and keeps an identical WinDivert driver or DLL in place even
while Windows holds it open. After Setup completes, open the client normally
and check the version in **Обновления**.

Successful full Setup records the existing transaction IDs and journal hashes
for the installation. Startup skips those exact journals during recovery.
A failed Setup or a subsequent change to a pending journal still permits recovery.
On clients running 3.0.3 or later the preparation worker is supervised until
handoff, and its elevated updater survives the backend service stop.

### Recovering an interrupted inventory update

Journals survive termination/reboot. The next GUI launch starts the retained
runner to finish recovery. If the installed GUI cannot start, run the retained
copy from an elevated PowerShell session, substituting the transaction ID:

```powershell
$work = "$env:ProgramData\BigBrotherClientUpdates\<transaction-id>"
& "$work\runner\BigBrother Client.exe" --apply-update $work
```

Backups and journals are retained after success or failure. Administrators may
remove finished (`complete`, `restored`, `failed`) transaction directories after
reviewing the result. Keep pending (`backing-up`, `applying`, `restoring`)
transactions until recovery finishes. If restoration itself fails, its journal
and backups remain pending and the progress window reports their location;
disk or permission failures cannot guarantee automatic recovery.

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

`installer/client-payload-v1.txt` records the fixed 13-file layout understood by
the first process-monitor clients. Keep this historical list intact. Without
format negotiation, an update package only extracts when its layout matches
that contract. Older unversioned packages with that layout can also be read by
the inventory-aware updater.
