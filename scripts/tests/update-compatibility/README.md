# Client upgrade compatibility tests

From a checkout with release history, run the historical payload checks with the .NET SDK and Python 3.11 or later.

```sh
python3 -m unittest discover -s scripts/tests -p update_compatibility_test.py -v
```

The test compiles the file-list declarations, validation statements and path checks from the immutable 2.1.0, 2.1.1, 2.2.0 and 3.0.0 client sources. It compares them to the file layouts from the corresponding installer sources. Cases include the 2.2.0 rejection of the added monitor, a missing executable and a substituted filename with an unchanged file count.

To test release artifacts with Wine and the project’s Inno Setup compiler, set the following paths, pointing each at a built update executable with its matching publication manifest next to it.

```sh
BB_COMPAT_BRIDGE_UPDATE=/packages/BigBrother-2.2.1-Client-Update.exe \
BB_COMPAT_FIXED_UPDATE=/packages/BigBrother-3.0.1-Client-Update.exe \
BB_COMPAT_MODERN_UPDATE=/packages/BigBrother-3.0.1-Client-Update.exe \
xvfb-run -a python3 -m unittest discover -s scripts/tests -p update_compatibility_test.py -v
```

Each package's manifest hash and size are checked before extraction in a fresh Wine prefix. The tests compare the 2.2.1 and 3.0.1 compatibility packages against each historical runner and check the embedded version against the publication. The modern package test negotiates format 2 and verifies every listed digest against the extracted bytes. It then rebuilds the installer with one extra nested component and checks that the released format-2 client reader accepts the expanded payload. Legacy extraction must fail before writing any payload files. For later releases, point `BB_COMPAT_MODERN_UPDATE` at the new update and keep both compatibility packages pinned. Setting one path exercises that package in isolation.

## Windows service migration

Use a disposable Windows VM snapshot for each starting version (2.1.0, 2.1.1 and 2.2.0). Install and register the historical client, connect it to the test server, and enable the bridge and current full Client Setup publications. Close the frontend. In an elevated PowerShell console on the VM, run the script with both publication manifests.

```powershell
.\Test-LegacyClientUpgrade.ps1 -FromVersion 2.2.0 `
    -BridgeManifest '\\server\updates\BigBrother-2.2.1-Client-Update.manifest.json' `
    -SetupManifest '\\server\updates\BigBrother-3.0.1-Client-Setup.manifest.json'
```

Approve both updates in the client when prompted. This exercises the installed GUI, authenticated publication retrieval, actual staged updaters, Windows service migration and the driver-backed health check. The script checks the SHA-256 recorded by each completed transaction, GUI product version, version marker, retained client identity, new backend service and installed monitor. Restore the VM snapshot before repeating the test for another starting version.
