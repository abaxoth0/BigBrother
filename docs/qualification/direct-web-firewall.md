# Direct HTTP and HTTPS firewall qualification on Windows 10

The installed BigBrother Firewall service ran its direct network filter on Windows 10 Pro build 19045. The test policy admitted `allow.bbqual.test` on TCP 80 and 443. A separate Linux host served both that name and `deny.bbqual.test` on the same IPv4 address, with one TLS certificate valid for both. The client reached the origin across the guest network.

## Results on December 11, 2026

**12 of 17 cases passed.** The filter kept the excluded hostname from reaching the origin in every case. All five browsers also lost access to the allowed HTTPS site with their normal TLS settings. The filtered runs produced 24 allowed page and image receipts and zero excluded receipts.

| Installed application | Plain HTTP | HTTPS with normal TLS settings | HTTPS with ECH disabled in disposable profile |
| --- | --- | --- | --- |
| Edge 158.0.4370.61 | Pass | Allowed page timed out | Pass |
| Chrome 158.0.8127.107 | Pass | Allowed page timed out | Pass |
| Firefox 148.0.2 | Pass | Allowed page timed out | Pass |
| Opera 142.0.6098.32 | Pass | Allowed page timed out | Pass |
| Yandex Browser 26.11.2.1267 | Pass | Allowed page timed out | Pass |
| Windows curl 8.13.0 | Pass | Pass | Outside browser profile matrix |

The five successful browser HTTPS cases used TLS 1.3 and HTTP/2. All plaintext cases used HTTP/1.1. The ordinary browser HTTPS failures left no allowed request receipt. A separate control verified that all five browsers and curl could reach that same HTTPS origin before filtering.

The installed firewall executable’s SHA-256 was `e51b3b69e3b4e98c8c3fe1358e3878363cb86b048000a68213060fa0b903e1d6`. The two filtered guest runs were `4232081367` and `8d2d75ba07`. The ordinary baseline was `1139c85b59`. Clear-SNI controls were `84377845e6` and the Firefox case in `9b6048c146`. The standalone curl baseline was `da55c9524a`.

## Controls and scope

The control runs admitted both names. Edge, Chrome, Firefox, Opera and Yandex each loaded both pages plus a 1×1 image over HTTP/1.1 and HTTPS with HTTP/2. All five also loaded both names in the controlled TLS case with ECH disabled. Windows curl 8.13.0 used Schannel and reached both names over plaintext HTTP/1.1 and TLS 1.2 with HTTP/1.1. The origin confirmed these requests by unique tokens.

Each filtered browser case used a fresh standard-user profile, navigated to the excluded name first, then opened a new tab for the allowed name and its image. A pass required the allowed page and image to reach the origin, the image to decode, and the excluded request to leave no receipt. Curl additionally exercised each hostname in a separate process. Browser automation used the installed executables. For the per-user Opera installation the coordinator copied the application into an administrator-owned fixture directory and verified its launcher and versioned executable hashes.

The fixture published no ECH configuration. The strict firewall rejects a ClientHello containing the ECH extension, which clients can also send as GREASE. The controlled TLS profile disabled ECH and QUIC. The origin checked that its successful TCP handshakes contained clear SNI and omitted the ECH extension. The ordinary HTTPS cases preserved the browser's TLS settings.

In the unfiltered HTTPS controls, **all five browsers used an HTTP/2 connection for a different hostname from the SNI in its handshake**. A firewall decision at the start of the connection cannot validate every subsequent encrypted HTTP authority. The filtered results cover the initial connection to the excluded name. Per-request isolation on an already admitted connection remains outside that qualification.

## HTTP/3 and policy changes

A standalone HTTP/3-only control reached the fixture with HTTP 200 on QUIC and an origin receipt. On the final firewall binary its request timed out and left no origin receipt. The request tokens were `BBH3c0cd9b39-baseline` and `BBH310061a35-final`. Browser fallback to TCP and acceptance of a real encrypted ClientHello were outside this test.

A separate probe changed the live policy while holding an HTTP/1.1 TLS connection open. The first request succeeded. The probe then timed out on the same connection after the first hostname was revoked, and a fresh connection to the newly allowed name succeeded. The origin subsequently received the timed-out request **after the original service configuration had been restored**.

| Moscow time | Observation |
| --- | --- |
| 19:46:03.695 | Origin received `BBWarm98449ff9-before` on connection `tcp-239`. |
| 19:46:08.834 | Origin received `BBWarm98449ff9-new` for the newly allowed hostname on `tcp-240`. |
| 19:46:10.633 | Guest controller recorded restoration of the original service paths and running states. |
| 19:46:11.778 | Origin received `BBWarm98449ff9-after` on the original connection `tcp-239`. |

TCP retransmission after filtering stopped could explain the delayed receipt. The test did not capture individual TCP segments. The separate 17-case browser/curl matrix had zero excluded tokens through its final post-restoration log capture at 19:46:54.815 Moscow. A post-restoration curl run reached both names over HTTP and HTTPS.

The guest coordinator removed all temporary test accounts, profiles, program directories and hosts mappings. The fixture CA was absent from the original user's and machine's Windows trusted-root stores. The host closed the listeners and removed the private fixture keys. The local raw browser logs and independent origin evidence were retained in `build/browser-matrix-guest`.

The repeatable preparation, guest launch and origin-receipt checks are documented in the [direct browser matrix](../../scripts/tests/browser-matrix/README.md).
