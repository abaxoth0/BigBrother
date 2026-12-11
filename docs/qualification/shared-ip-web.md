# Shared-IP website allowlisting on Windows 10

On 11 December 2026, Edge and Chrome enforced a prototype destination-domain allowlist under a standard Windows 10 Pro account (build 19045). In all four runs the origin confirmed Encrypted Client Hello (ECH) and served both hostnames over the same connection. Removing one hostname from the rules took effect on the next request while the other hostname remained usable.

## Results

| Installed browser | Origin protocol | Origin connection ID | Origin confirmed ECH | Excluded requests reaching the origin |
| --- | --- | --- | --- | --- |
| Edge 158.0.4370.61 | HTTP/2 | `tcp-1031` | Yes | 0 of 5 |
| Edge 158.0.4370.61 | HTTP/3 | `quic-1019` | Yes | 0 of 5 |
| Chrome 158.0.8127.107 | HTTP/2 | `tcp-1038` | Yes | 0 of 5 |
| Chrome 158.0.8127.107 | HTTP/3 | `quic-1026` | Yes | 0 of 5 |

Each run used a fresh browser profile. A private origin served `allow.bbqual.test` and `deny.bbqual.test` on one IPv4 address and port using one certificate valid for both. The origin logged a unique request token, the HTTP authority, the TLS handshake name, the negotiated protocol, ECH acceptance and a connection ID. HTTP/3 was explicitly selected in the HTTP/3 runs.

1. An unpacked Manifest V3 extension used Chromium’s declarative network request API to block HTTP(S) by default for the tested request types and allow the first hostname. The allowed page and its same-origin image loaded. A fetch and an embedded image targeting the second hostname were blocked.
2. A temporary rule allowed the second hostname. Its fetch and 1×1 image then reached the origin on the first hostname’s existing connection. The image decoded successfully. This positive control established that DNS, TLS and the test server could serve that hostname.
3. Removing the temporary rule blocked another fetch, an image and a top-level navigation to the second hostname. The browser reported `ERR_BLOCKED_BY_CLIENT`. None of the five denied request tokens appeared at the origin. A final request to the first hostname succeeded on the original connection.

During all four runs, temporary Windows Filtering Platform (WFP) rules limited the fixture user’s TCP and UDP access to that endpoint to the two installed browser paths. A standalone HTTPS client under the same account received `EACCES` and generated no origin receipt. The same client verified the fixture certificate and received HTTP 200 before the filters were installed and after removal. A [separate standalone application test](standalone-application-access.md) also demonstrated an explicit permit for one protected executable while denying a byte-identical copy at a different path.

## Test setup and remaining work

The browser prototype used a test-only public-key trust override scoped to the fixture certificate’s key and the disposable browser process. An earlier attempt to import the test CA prompted Windows for consent and was stopped. The passing browser runs reported no fixture root in the test user’s Windows trusted-root store. Cleanup verified removal of the temporary profile, accounts, WFP filters and test listeners, and confirmed the fixture CA was absent from the machine and original user trusted-root stores.

The installed BigBrother client and firewall were running. The extension received its test rules locally, and a separate WFP session installed the application rules. Product integration still needs installation and policy delivery for managed browser profiles, enforcement when browser policy is missing or stale, and verification of other browsers, application traffic and IPv6. The four runs establish the filtering mechanism for the tested cases. The [roadmap goal](../TODO.md) remains open.
