# Client update bridge 2.2.1

`scripts/build-legacy-update-bridge.sh <output-dir>` builds the compatibility
release from the pinned source commit of `v2.2.0-beta`. It needs that Git object,
the existing native build and installer toolchain, `patch`, and the .NET 10 SDK
with the Windows x64 WPF publish packs. The script applies the overlay in a
temporary directory, packages a Release build using the original 12-file update
extractor and generates its companion manifest. Keep the canonical filenames
when copying both files to the update share.

The first hop uses the original firewall service, IPC protocol, updater and
rollback behavior on an installed 2.1.x or 2.2.0 client. The 2.2.1 application
requests the migration Setup publication when a user checks for updates.
Approval downloads the selected full Setup into protected local staging and
launches the retained bridge runner. The runner validates the published size,
SHA-256, setup product identity and version before stopping the legacy service
and backing up the installation. Setup migrates services in the existing
directory. The bridge maps the legacy service's startup and running preferences
to the replacement services.

After an interrupted Setup, reopening the client resumes the verified package.
If the installed GUI is unavailable, launch the transaction's retained runner
from an elevated PowerShell session:

```powershell
$work = Join-Path $env:ProgramData 'BigBrotherClientUpdates\<transaction-id>'
& "$work\runner\BigBrother Client.exe" --apply-update "$work"
```

The transaction directory contains the installation snapshot and `setup.log`.
The bridge records completion after Setup exits successfully and the installed
GUI and version marker match the published version.

Run `dotnet run --project compat/client-update-bridge/tests/BridgeTests.csproj`
to check the bridge's package verification and startup choices.
