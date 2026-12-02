# Common application version

The repository root `VERSION` contains the common release version.
Use three numeric components, such as `2.1.0`, without quotes or a `v`
prefix. Each component must be between 0 and 65534. Commit this file with the
release changes and rebuild all applications after changing it.

The version is embedded at build time. Installed applications do not need access
to the repository or a separate `VERSION` file at runtime. WinDivert and the
native WPF dependencies retain their own upstream versions.

## Visual Studio in the Windows VM

Keep `VERSION`, `Directory.Build.props` and `Directory.Build.targets` in the
repository root above the frontend projects. Open the solution in
`app/client/frontend` or `app/server/frontend` in Visual Studio. MSBuild reads
the common version for both frontends and their shared library; Python, Make and
Linux build scripts are not required for this step. The version file is also an
input to Visual Studio's up-to-date check, so editing it triggers a new build.

Both frontends show the version at the bottom of their navigation sidebars.
The client Updates tab uses the running frontend's embedded version.
Assembly and Windows file versions use four
components (`2.0.0.0`), while the informational/product version remains `2.0.0`.
Remove any separate version overrides from project or publish settings.

In Solution Explorer, right-click **BigBrother Client** or **BigBrother Server**,
choose **Publish**, and select **FolderProfile**. The application includes
`BigBrother.Frontend.Shared` when published. Match the Debug or Release
configuration to the installer build. The profile writes the self-contained
Windows x64 executable and native WPF DLLs directly to `dist/client-frontend`
or `dist/server-frontend` in the same checkout.

## Native and Go builds

`scripts/build.sh Debug` or `scripts/build.sh Release` builds all daemons and the notification
helper with the common version.
Individual builds also work:

```sh
make -C app/firewall release
make -C app/notifications release
make -C app/client/backend release
make -C app/server/backend release
```

The native Makefiles validate `VERSION` with Python 3, pass `BB_VERSION` to the
C/C++ compiler and embed Windows version resources. The Go Makefile generates
the same resources and passes `-ldflags '-X main.productVersion=2.0.0'` with the
actual version read from the file. A bare `go build` without this linker flag
reports `development`; use the Makefile for release binaries.

All four native/Go applications support `--version` without starting their
normal work. Windows Explorer's executable properties also show the product
version for all six applications.

## Installers and update manifests

For a Release payload, publish from the clean candidate revision with `python3 scripts/release.py frontends /path/to/payload`. This records frontend input hashes and SDK details for qualification. Release packaging uses `dist/historical-archive` by default. Set `BB_UPDATE_BRIDGES` to use an external verified archive. [Release qualification](INSTALLERS.md#qualifying-and-promoting-a-release)

```sh
scripts/build-installers.sh Release /path/to/payload /path/to/installers
```

Installers and update manifests read `VERSION` automatically. Inno Setup checks
the embedded product version of every BigBrother executable in the payload and
fails when a binary is stale, including a frontend copied from the VM.

Release notes use the matching CHANGELOG.md release heading when present,
otherwise `Unreleased`. The build script accepts an optional changelog path as
its fourth argument; package and notes versions are selected automatically. See
[INSTALLERS.md](INSTALLERS.md) and [CLIENT-UPDATES.md](CLIENT-UPDATES.md).
