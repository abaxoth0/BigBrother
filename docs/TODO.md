## Shared IP addresses and remaining work

**Connection reuse remains unresolved.** Defer deeper research into enforcing each encrypted request on an already admitted connection. This is a known limitation of the experimental filter and does not block the current release. The next implementation work is QUIC and IPv6.

In [direct inspection mode](CLIENT-BACKEND.md#direct-web-hostname-inspection), DNS filtering reduced cross-host HTTP/2 reuse in all five [Windows 10 browser tests](qualification/direct-web-firewall.md) when the browser performed a fresh lookup. A cached answer or an origin already considered authoritative can remove the need for a lookup. The firewall cannot read the encrypted HTTP authority of each subsequent request. Shorter DNS or connection lifetimes cannot guarantee per-request isolation. [HTTP/2 connection reuse](https://www.rfc-editor.org/rfc/rfc9113.html#section-9.1.1) · [HTTP/2 ORIGIN frames](https://www.rfc-editor.org/rfc/rfc8336.html#section-2.4)

For later research, measure both fresh and warm DNS caches, subresources, multiple authorities on a shared certificate, origin advertisements and revocation during an open connection. Use origin receipts to verify each request and distinguish a delayed delivery from a block. Keep testing unmodified desktop applications. The [earlier browser proof of concept](qualification/shared-ip-web.md) used a different architecture.

[Browser policies](BROWSER-NAME-POLICY.md) address genuine ECH only on supported managed browsers. A shared ECH public name still cannot identify the inner hostname for arbitrary applications. Keep this limitation visible when authorizing a public name or a broad wildcard. Legacy address filtering remains the default and does not isolate websites sharing an IP.

## Existing issues

## Feature ideas

- **Client groups and separate policies** (medium–large): assign different whitelists to departments, classrooms, or individual machines.
- **Full IPv6 whitelist support** (large): filter IPv6 destinations instead of choosing between blocking or allowing all IPv6 traffic.

- **Add interactive visualizer for client-server network** (medium-large): this will help to find machines that looses connection. This must be interactive in a sense that user on server will be able to organize this scheme as they want, to match physical layout of machines in a network.
- **Blocked traffic dashboard** (medium–large): aggregate blocked destinations by client, with counts and last occurrence, to simplify troubleshooting.

- **Whitelist history and rollback** (medium): review changes and restore a previous version when an edit breaks access.
