# Client updates from a shared directory

The client frontend submits approved metadata to INSTALL_CLIENT_UPDATE. The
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

The server publishes a package location; it does not configure a Windows share,
copy the package, or serve the executable. The source can be a UNC path or a
mapped drive, for example `Z:\shared\tmp\BigBrother Updater.exe`. The same path
must resolve on every target client. Clients only execute their verified local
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

## Release signatures

Keep the RSA private signing key on a release workstation separate from the publishing server. Provision its public SubjectPublicKeyInfo PEM in the 64-bit machine registry on the server and each updated client. For a new signing identity, generate the key on the release workstation and deliver only the public key to the machines through your trusted administrative channel.

```sh
openssl genpkey -algorithm RSA -aes-256-cbc -pkeyopt rsa_keygen_bits:3072 -out release-private.pem
openssl pkey -in release-private.pem -pubout -out release-public.pem
```

On each target, run 64-bit PowerShell as administrator with your verified public key.

```powershell
$key = New-Item 'HKLM:\SOFTWARE\BigBrother\Updates' -Force
New-ItemProperty $key.PSPath -Name ReleasePublicKey -PropertyType String -Value (Get-Content .\release-public.pem -Raw) -Force
```

After verifying the candidate and the hash index for the historical bridges, sign the exact update and setup artifacts on the release workstation. The command writes a detached `.exe.sig` beside each package, leaving the frozen executables and manifests intact.

```sh
python3 scripts/sign-client-release.py --key release-private.pem /path/to/qualified/BigBrother-*-Client-{Update,Setup}.exe
```

The signature binds the package version, file name, size and SHA-256. Copy each signature alongside its manifest and package. The server verifies all routes before publication and rechecks stored publications before distribution. The client verifies the publisher with its own configured key before executing an update. Existing unsigned publications require signing and republication. Older client binaries receive the server's verification until they have been upgraded. To rotate the publisher key, use the same trusted administrative channel on both sides, sign the artifacts again and republish.

Copy the following files from the installer output directory to the **same
shared folder**. Keep the filenames and the companion `.manifest.json` for each
executable. An administrator can reuse the two transition packages across
future releases.

- `BigBrother-<target>-Client-Update.exe` and its manifest
- `BigBrother-<target>-Client-Setup.exe` and its manifest
- `BigBrother-2.2.1-Client-Update.exe` and its manifest
- `BigBrother-3.0.1-Client-Update.exe` and its manifest (also the target update for 3.0.1)

The build script stages the transition packages alongside the current release.
Release builds extract those packages, run the historical validators, test a
service migration, and compile a package with one extra component. The full
test matrix and the Windows VM procedure are in the
[compatibility test guide](../scripts/tests/update-compatibility/README.md).
Keep the original 2.2.1 and 3.0.1 executables and manifests in the immutable release archive with their SHA-256 index. The checked-in compatibility tests retrieve the pinned validator source from Git. Reuse those exact historical inputs for later releases.

The target update contains the current executables, native DLLs, version marker
and a package-generated file inventory. An inventory-capable updater requests
it during extraction and verifies its contents before stopping services. The
inventory also records which shipped files can be retired on subsequent updates.

In the server frontend,
open **Настройки → Обновления**, click **Обзор…** under
**Обновления клиентов**, select the target **Client-Update** EXE, then click
**Опубликовать**. The path can still be edited when needed. The frontend converts
mapped drives to UNC paths before publication: `Y:\release\update.exe` becomes,
for example, `\\fileserver\updates\release\update.exe`. Clients use that UNC
path directly, regardless of whether they map the share as `Z:`, another letter,
or do not map it at all. Local disk paths cannot be published; select the file
through its shared UNC path even when the share is hosted on the server itself.
The server frontend checks the size and SHA-256 of each artifact before submitting the release. All routes are published or withdrawn together. The server
service never needs access to the mapped drive. Metadata is saved through the
administrator frontend pipe and delivered to authenticated clients over pinned
TLS. Remote clients cannot publish an update. **Убрать обновление** stops
advertising the package without deleting shared files.

Both frontends run elevated, so a drive mapped in Explorer may be invisible to
them. The server can resolve active mappings and the current account's saved
drive mappings without changing UAC policies or remapping drive letters. Saved
UNC locations also appear in the file picker's shortcuts. Use **Сетевая папка…**
if the file picker cannot access the share: select a saved UNC location or enter
`\\fileserver\updates`, then open the folder and select the EXE. Nonpersistent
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

## Installation and recovery

Open the client's **Обновления** tab and click **Проверить обновления**. This
loads metadata and release notes without copying or executing the shared package.
The tab shows installed/available versions and the selected changelog sections.
Click **Установить обновление** to copy and install the reviewed package. The
client rechecks its version, hash, size and location before copying; if the server
changed the package, check again to review the current release. Background update
polling, automatic installation and backend update announcements are disabled.
Recovery of an already interrupted installation runs before the normal frontend
opens and does not require a running backend, so a damaged backend cannot prevent rollback.

The update runs with required administrator rights and an explicit `runas`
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
driver replacement. An in-use driver that cannot be replaced causes rollback;
the updater never schedules untracked replacements for reboot.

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
