# Client controllers on Windows 10

On December 23, 2026, a Windows 10 Pro x64 guest (build 19045) ran the installed
client, WinDivert, and a local 3.0.12 server with one enrolled client. The
client started at 3.0.13 with the firewall stopped. Versions 3.0.14, 3.0.16
and 3.0.17 below identify local signed QA builds only. No release was published.

## Reproducing the restart regression

Use a console that stays available if the guest loses network access. Run two
HTTP listeners on the same address and confirm both return 200 with filtering
off. Allow only the first port in the server whitelist, keep any necessary
management rules and enable filtering. Verify the first request succeeds and
the second times out. Run the client daemon's `restart-firewall` command,
read `whitelist` immediately and repeat the allowed request before the
next server refresh. Repeat with the packet worker forcibly terminated,
waiting for its controller to start a replacement.

- With the initial migration (`95d66a4`), restart returned OK with an empty
  list. Allowed requests timed out. One recovery took 11.8 seconds. The
  guest's management tunnel also disconnected during testing.
- With session rules restored on restart (3.0.16), each of six restarts
  produced a new worker, returned the expected list and passed the first
  HTTP request. Restart and readback took 223–340 ms. The denied port timed
  out before and after the series. Following a forced worker exit, the
  replacement accepted the policy and both port checks passed again.
- While the packet worker was stopped, the server changed the allowed port.
  The first read after start showed the new port. Reverting the policy
  restored the original port.

## Other guest checks

| Check | Observed result |
| --- | --- |
| Signed upgrade from 3.0.13 to 3.0.14 | The registered client migrated with packet filtering still stopped. The journal completed and all 19 payload hashes matched. |
| Controller and worker lifetimes | The firewall controller, packet worker, proxy worker and interactive process monitor recovered after individual forced exits. After a backend crash, enforcement stopped and the proxy worker stayed up. Starting the backend restored enforcement and the server session. |
| Direct web inspection | Two test names shared an IPv4 address. Both reached the HTTP and HTTPS origin before filtering. Only the allowed name reached it during filtering and after worker recovery. The private HTTPS fixture used a test certificate with verification skipped. |
| Application policy | A disposable program launched under a limited task with filtering off. Enabling its exclusion produced Windows error 1260 with the packet worker stopped. |
| Full Setup and managed proxy | Setup enabled the independent proxy. PowerShell HTTPS requests through the proxy returned 200 for the allowed site and 403 for the excluded site. |
| Signed upgrade from 3.0.14 to 3.0.16 | The backend, firewall and proxy resumed. All 19 hashes matched. Client identity and proxy trust were preserved. |
| Failed 3.0.17 update | Holding the payload inventory open for reading prevented its replacement during installation. The journal reached `restored`. All 19 hashes matched 3.0.16. The services, server policy and client key survived. Both port tests and both proxy HTTPS checks passed again. |
| Native Windows suites | Client and server WPF suites, updater companion services and scheduled execution passed. |

## Findings on December 23

Windows curl with default Schannel revocation checking failed against the
proxy-issued certificate with `CRYPT_E_NO_REVOCATION_CHECK` (0x80092012).
A diagnostic request with best-effort revocation succeeded. The default TLS
settings remain unchanged. The rollback dialog reported access denied without
confirming recovery, so check the journal and installed version after failures.

This run covered one guest with a local server. Multi-machine behavior,
physical reboot, interrupted power and replacement of a loaded driver across
reboot remain unverified. The original 44 client and 28 server files were
verified against backups before restarting the original client.

## Windows 10 retest on December 26, 2026

The two findings above were retested separately on the guest.

**Managed HTTPS.** The same Windows test harness ran the proxy from
`ea8d8df` and the version with OCSP stapling. Each used a temporary local CA,
an explicit loopback proxy and a policy callback allowing `example.com:443`.
Windows curl 8.13.0 used Schannel with revocation checking enabled. Each run
made one request capped at TLS 1.2 and two with the default TLS negotiation.

- All three original requests failed with curl exit 35 and
  `CRYPT_E_NO_REVOCATION_CHECK`.
- All three patched requests returned HTTP 200. The native HTTPS tests also
  verified signed status on the TLS connection, reuse of a saved CA, rejection
  of a second hostname on the same IP and rejection of an untrusted upstream.
- The fixture removed its test roots. The installed browser policies and
  proxy service configuration stayed unchanged.

**Updater.** The installed 3.0.13 launcher opened a signed local 3.0.18 QA
bundle containing the new engine. A read handle on `client-payload-v2.txt`
prevented replacement during application and was released when recovery
began. The dialog reported both the restored installation and the access
error. The journal reached `restored`. All 17 original payload hashes matched,
and comparison with the pre-test backup found no changes outside runtime logs.
The original client and firewall services resumed and the server stayed stopped.

The pending-recovery message and backup location were covered by automated
tests. The guest exercise covered a successful rollback. No release was
published.
