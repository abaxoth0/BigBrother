# Direct HTTP and HTTPS firewall qualification on Windows 10

## IPv6 and IPv4 qualification on December 16, 2026

The Windows 10 Pro guest (build 19045) ran the firewall from `8d74df4` as an installed service with a temporary client directory and an offline fallback policy. A separate Linux fixture provided private DNS and two sites sharing one address and one certificate. The BigBrother server was stopped. These runs cover local enforcement on the client. They do not exercise remote management between two Windows machines.

The policy used `block_ipv6=0`, `inspect_web_names=1`, `*.bbqual.test:{80|443}` and `!deny.bbqual.test:{80|443}`. Each of the five browser versions listed below ran HTTP, ordinary HTTPS, clear SNI and a fresh-lookup HTTP/2 reuse case as a standard user. Windows curl ran HTTP and HTTPS. The verifier checked each browser result against independent origin logs and earlier successful controls for the same browser, version and mode.

| Origin | Filtered cases passed | Expected allowed requests received | Excluded requests received |
| --- | ---: | ---: | ---: |
| IPv6 `fd42:bb:16::10` | 22/22 | 44/44 | 0 |
| IPv4 `192.168.122.1` | 22/22 | 44/44 | 0 |

The IPv6 fixture returned AAAA records and empty A answers. All 66 expected requests arrived in the unfiltered controls. The verifier checked the IPv6 destination on every receipt in both phases. Connection reuse remains [partially mitigated](../TODO.md#shared-ip-addresses-and-remaining-work).

### Startup, DNS and endpoint checks

- Before the startup fix, an exact hostname could be unavailable even 16 seconds after starting the firewall. The firewall now reads the saved IPv6 setting before its first DNS lookup. After three consecutive restarts with an empty DNS cache, the service logged a successful AAAA lookup and the first HTTP request succeeded each time. All six applications also passed ordinary HTTPS with the exact hostname rule.
- Both DNS transports resolved all three test names in the controls. During direct inspection only the allowed name reached the test resolver. Excluded and unlisted UDP queries returned REFUSED. Windows reported either a timeout or no packet for blocked TCP queries.
- With a bracketed IPv6 literal, HTTP worked on the allowed port in both address and direct inspection modes. An unmatched port, a tied exclusion and the blanket block each prevented access.
- Two byte-identical executables in different paths under Program Files reached the private TCP endpoint before filtering. With filtering active only the pinned executable reached it. The first IPv6 build blocked a same-process TCP pair on `::1`. After the firewall began checking both owners in the Windows IPv6 TCP table, this test passed. A separate process could connect to the test listener only with filtering off.

**Stopping the firewall ends enforcement.** In a separate HTTP check on a preliminary build, a request to an excluded name timed out. The test script stopped the services immediately afterwards. The origin recorded the request about five seconds after the timeout. On the final build, keeping filtering active for more than a minute after the timeout produced no such receipt. A timeout alone cannot prove that a request will never arrive.

### Test environment and evidence

Initially Firefox and curl reached the private IPv6 site while the Chromium browsers requested A records only. Adding an on-link route for the [Chromium IPv6 connectivity check](https://raw.githubusercontent.com/chromium/chromium/main/net/dns/host_resolver_manager.cc) restored Chrome, Yandex and Opera in this lab. Edge also needed the temporary on-link route for `2000::/3`. Both phases then ran on the same isolated network without an IPv6 internet gateway. The guest's original routes, DNS settings and service paths were restored.

The [test guide](../../scripts/tests/browser-matrix/README.md#ipv6-only-origin-and-dns) describes the fixture and checks. The tested firewall's SHA-256 was `e4d736870eae7e8d53169230cc6cd31a44f65bb10e8fd7d59f9268e98f1992d9`. Local logs under `build/v6qa/matrix` include IPv6 controls `4b1ec08036` and `55e138a729`, IPv6 filtered runs `2cb103f8ba` and `634cd048ab`, exact-rule run `5598364050` and IPv4 filtered runs `67ba6ad150` and `b2299ac245`. The IPv4 controls came from the earlier qualification below. In the first IPv4 run of Chrome, Opera and Yandex (`7480b90917`), the test runner timed out connecting to Yandex’s local debugging port before the clear-SNI navigation. The other 11 cases passed. All 12 passed on the sequential rerun with unchanged rules and binaries.

## December 16 DNS and application qualification

**22 of 22 cases passed with DNS filtering and a wildcard rule.** The Windows 10 guest ran the release firewall with SHA-256 `10ea1f8a8cb57672328aefd4bb76dee7ea388a7ad961b7be151f7772584126e0` and local fallback rules `*.bbqual.test:{80|443}` and `!deny.bbqual.test:{80|443}`. Both test sites used one IPv4 address and certificate. The separate Linux test host supplied DNS, the website and a test TCP endpoint. The BigBrother server service was stopped. These tests cover the client’s local enforcement.

| Standard-user application | HTTP | Normal HTTPS | Clear SNI control | Allowed page, then excluded image |
| --- | --- | --- | --- | --- |
| Edge 159.0.4402.55 | Pass | Pass | Pass | Pass |
| Chrome 158.0.8127.107 | Pass | Pass | Pass | Pass |
| Firefox 148.0.2 | Pass | Pass | Pass | Pass |
| Opera 142.0.6098.32 | Pass | Pass | Pass | Pass |
| Yandex Browser 26.11.3.960 | Pass | Pass | Pass | Pass |
| Windows curl 8.13.0 | Pass | Pass | Outside scope | Outside scope |

The 22 controls produced 66 expected requests. The final filtered runs produced all 44 allowed requests and zero excluded requests. Each ordinary browser HTTPS case required independent handshake evidence for the ECH extension. The ordinary fixture had no ECH configuration. All eight firewall regression executables also passed in Windows. Local evidence in `build/dns-qa` includes controls `dcea3e2c0c` and `f58009e511`, filtered runs `8c0c39b659` and `fb7b1457ca`, and independent DNS and HTTP receipts. An earlier build also passed the matrix before TCP lifecycle handling was refined. The final release repeated ordinary HTTPS with exact hostname rules in all five browsers (`fae0aaa1e0`). The ten allowed requests arrived and no excluded requests reached the server.

### What the reuse test establishes

The test used the private network resolver, fresh browser profiles and a cleared Windows DNS cache between phases. No hosts file mappings were used. With filtering off, all five browsers fetched an image from the second hostname on the first hostname’s existing HTTP/2 connection. With filtering on, each browser reported an image error for the excluded site and then loaded the allowed image on the original connection. No excluded request reached the origin.

**This is a mitigation for fresh lookups.** The packet filter cannot see later encrypted request authorities on an admitted connection. Cached names and origins already known to the client may require no fresh lookup. A name allowed on another port can also remain resolvable. Per-request enforcement on reused connections remains [open for later research](../TODO.md#shared-ip-addresses-and-remaining-work).

The resolver returned the same A record for the allowed, excluded and unlisted test names in separate UDP and TCP controls. With filtering active the allowed name resolved over both transports. Excluded and unlisted UDP queries returned REFUSED. Their TCP queries timed out. Only the allowed test name reached the upstream resolver during this filtered comparison.

### Managed browsers and standalone applications

The managed-browser comparison `82b8842695` passed eight HTTPS and reuse cases across Chrome, Edge, Firefox and Yandex with the [administration tool](../BROWSER-NAME-POLICY.md) applied on an earlier build. This included a DNS policy for Yandex. It does not establish that the consumer Yandex edition honors the enterprise setting.

A separate comparison used the private ECH-capable TLS server with application-managed DNS over HTTPS and the packet firewall stopped. The initial fixture did not produce a valid positive control on Chrome and Edge. After adding the explicit target, port and HTTP/2 protocol to the HTTPS record, the server confirmed genuine ECH on Chrome, Edge and Firefox (`cfe46dbc96`). Applying only the ECH policies preserved page and image access without ECH acceptance in all three browsers (`1e90e400d1`). Firefox still sent a dummy extension. Browser policies were restored and registry rollback tests passed on Windows PowerShell 5.1. Opera and Yandex have no verified ECH switch here.

Two byte-identical native TCP clients ran under a temporary standard account from different paths under Program Files. Both reached the private endpoint before filtering. With the application rule in place, only the configured executable produced a server receipt. The copy timed out. Both reached the server again after restoration. The exception was scoped to the approved path, SHA-256 digest and TCP endpoint. It does not inspect a trusted program’s encrypted requests.

The guest controller restored the original DNS configuration and service paths and running states. It removed all temporary test users, profiles and directories. The private listeners were stopped and the fixture keys removed. The [test guide](../../scripts/tests/browser-matrix/README.md) describes the DNS, reuse and ECH comparisons.

## Earlier December 16 exact-rule qualification

**17 of 17 cases passed under standard Windows accounts.** Edge 158.0.4370.61, Chrome 158.0.8127.107, Firefox 148.0.2, Opera 142.0.6098.32 and Yandex Browser 26.11.3.960 each passed plaintext HTTP, ordinary HTTPS with an ECH offer, and HTTPS with ECH disabled. Windows curl 8.13.0 passed both HTTP and HTTPS. The paired controls produced 51 expected requests. The filtered cases produced 34 expected requests for the allowed name (page and image) and zero requests with the excluded tokens. The seven Windows firewall regression executables also passed.

The previous parser classified every ECH offer as an unknown hostname. A browser can send a dummy ECH offer (GREASE) when the server publishes no ECH configuration. That version of the parser retained the visible outer SNI of a well-framed offer. That build required an exact rule for that hostname and port, a matching live DNS answer for the destination and an allow priority above every matching exclusion. Setting `reject_ech=1` restores the previous behavior. [Client settings](../CLIENT-BACKEND.md#direct-web-hostname-inspection) · [RFC 9849 §6.2](https://www.rfc-editor.org/rfc/rfc9849.html#section-6.2)

The guest ran the release firewall binary with SHA-256 `c6d8eb20919b0ac3eaf27bd83adc0aef0f613034609f989fae8d3c1fa2501dee` under the installed service name using a temporary client directory. The local fallback rules were `allow.bbqual.test:{80|443}` and `!deny.bbqual.test:{80|443}`. Both test names resolved to the same private address. The five browsers used their ordinary TLS settings for the HTTPS regression and separate disposable profiles with ECH and QUIC disabled for the comparison. The origin served one certificate covering both names and published no ECH configuration. The verifier required the ECH extension on ordinary browser HTTPS connections.

The baseline runs were `3f24ac89d4` and `8338ffa082`. The Yandex HTTP control was repeated as `319d244553` after the runner encountered a locked DevTools port file. Filtered runs `73888b7855` and `917ad9e615` supplied Firefox, curl, Yandex and Opera. The origin stopped during the first Edge and Chrome attempts. After restarting it, all three cases for each browser were repeated in `50a05be27a` and `b9b7a2b964`. The counts above use the complete repeats. The verifier matched each case to its application version, transport, original handshake and unique request tokens. Local evidence is under `build/ech-check`.

A separate Chrome comparison (`57ad3b4040`) enabled `reject_ech=1`. The allowed HTTPS page timed out with ordinary TLS settings and left no origin receipt. With ECH disabled, Chrome loaded the same page and its image over HTTP/2. Neither attempt produced an excluded receipt. This comparison is separate from the 17 cases above.

After testing, the guest restored the original service paths and states, removed the temporary hosts entries and cleaned up all disposable users and profiles. The host stopped the test origin and removed the private fixture keys.

A real encrypted inner hostname remains invisible. An explicit grant for a shared ECH public name can authorize connections for other sites behind it. The HTTP/2 reuse limitation described below also applies to the revised filter.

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

The fixture published no ECH configuration. The December 11 firewall rejected a ClientHello containing the ECH extension, which clients can also send as GREASE. The controlled TLS profile disabled ECH and QUIC. The origin checked that its successful TCP handshakes contained clear SNI and omitted the ECH extension. The ordinary HTTPS cases preserved the browser's TLS settings.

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
