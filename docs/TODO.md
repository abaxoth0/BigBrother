## Highest priority

**Preserve website allowlist boundaries on shared IP addresses.** Direct filtering can grant access to an address after an allowed hostname resolves to it. An unrelated site on the same address and port can then inherit that access. This is the first filtering improvement to investigate. Existing releases can proceed while it is being qualified.

The acceptance case is two hostnames on one address and certificate. A standard user can reach the allowed site, while requests to the excluded site, including subresources of an allowed page, never reach the origin. Check HTTP/2 connection reuse, HTTP/3, Encrypted Client Hello, and a policy change on an open connection. Qualify standalone application access separately so an exception for one program cannot grant the same endpoint to every program.

The client firewall has an experimental [direct hostname inspection mode](CLIENT-BACKEND.md#direct-web-hostname-inspection). The [five-browser Windows 10 qualification](qualification/direct-web-firewall.md) passed all 17 cases with exact hostname rules, including ordinary browser HTTPS with GREASE. The priority stays open until a solution covers encrypted names and later encrypted requests on reused connections. The [earlier browser proof of concept](qualification/shared-ip-web.md) evaluated a different architecture.

## Existing issues

## Feature ideas

- **Client groups and separate policies** (medium–large): assign different whitelists to departments, classrooms, or individual machines.
- **Full IPv6 whitelist support** (large): filter IPv6 destinations instead of choosing between blocking or allowing all IPv6 traffic.

- **Add interactive visualizer for client-server network** (medium-large): this will help to find machines that looses connection. This must be interactive in a sense that user on server will be able to organize this scheme as they want, to match physical layout of machines in a network.
- **Blocked traffic dashboard** (medium–large): aggregate blocked destinations by client, with counts and last occurrence, to simplify troubleshooting.

- **Whitelist history and rollback** (medium): review changes and restore a previous version when an edit breaks access.
