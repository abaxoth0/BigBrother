# Windows 10 update and whitelist regression checks

Run this test on a disposable guest with console access. Keep a rule for the management connection active throughout testing. Stop the client service before removing that rule if the guest depends on it for remote control.

## Reproduction

1. Install both Setup programs. Open server settings before editing anything. Save should be disabled. Edit one field and check that Save becomes available. Refresh the connection and check that the draft remains.
2. Open the client's Updates page while enrolled with the server stopped. Expect a connection message. An unregistered client should instead get registration instructions. Start the server and check again.
3. In BigBrother Installer, select the signed bundle for the installed version. Expect the current-version message in the status line, no error dialog and no new install transaction.
4. Publish a newer signed bundle from an approved UNC folder. Invoke the client checkbox through the Windows UI Automation Toggle pattern. Confirm that the display agrees with the DWORD `VerifyClientUpdate` in `HKLM\SOFTWARE\BigBrother\Updates` after both toggles.
5. With verification enabled and no published GitHub checksum for the test version, enable automatic updates for that folder. Leave the page open, type an unsaved folder change and run the **BigBrother Client Updates** task. Wait for the task to finish and allow two seconds for display refresh. Compare the visible timestamp and error with `Status` under the `Managed` subkey. The draft folder should remain, `LastAttempt` should be absent and the installed version should be unchanged. Disable scheduling before continuing.
6. Check for updates, withdraw the offer on the server and click Install on the client. Expect a prompt to check again in the same window. Check that the offer and Install action are cleared and no new transaction appears.
7. Republish and install from that window. Check the source version, destination version and final phase in the new journal. Confirm that the services restart and the server reports the same client and current policy revision. Reopen the client and check for updates again. Expect no offer. The completed transaction should retain its journal and extraction log. Check that the package, payload, backup and runner are gone.
8. Import a plain file named `Example.wl` containing `sample.test:443`. Check that the server creates Example. Export and reimport a named list with `[3]` on its first content line and `example.test` on its next line. Activate it together with a list containing `[2]!example.test`. The server checker must allow `example.test:443`. In a multi-list file, verify independent handling of valid, empty and invalid sections.
9. Add 500 names from `host1.test` through `host500.test`. Search for `host500` in the formatted client view, then select the raw view. Expect one line and a count of one. Search for `host501` and expect no lines and a count of zero.

## December 21, 2026 run

Windows 10 Pro x64 ran both services on one machine with an administrative desktop and a local SMB share. Both 3.0.12 Setup programs from `cbdfa80` returned zero. The next build, 3.0.13, changed only VERSION in a local QA clone. No release was published externally.

- The first client launch reclaimed about 6.1 GB of disk space from 14 finished transactions. All 16 journals survived. Two transactions belonging to different installation paths retained their payloads.
- The installed client showed the offline message and saved accessibility toggles in both directions. The open page reported the scheduled checksum failure and retained the edited folder. The current local bundle showed inline information. The stale offer test retained the original window handle and transaction count.
- The signed manual upgrade with optional GitHub verification off completed. All seven client executables reported 3.0.13. The client reconnected with the same policy revision. The new transaction retained only the journal and extraction log after reopening the client.
- Server Save was disabled on first load. The Windows desktop suite exercised draft preservation. Native and pipe tests covered missing registration. The installed client kept its existing registration.
- The imported list retained its priority against the competing exclusion. The server passed 53 base and 55 temporary-list checker cases. The mixed import accepted two sections and reported one invalid section. The client showed the correct results for both searches across 519 rules.

This run did not establish remote machine-account share access, a successful public GitHub checksum match, an unattended product upgrade, recovery after power loss or behavior on a separate standard-user desktop.
