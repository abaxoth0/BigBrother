# Big Brother Messaging Protocol (BBMP)

## Overview

BBMP (Big Brother Messaging Protocol) is a simple text-based protocol used for communication between all components of the Big Brother system:

- **Client Backend** (`\\.\pipe\BigBrother.Client.Backend`) - Daemon client backend
- **Server backend** uses TLS over TCP on the configured port (default 1984).
- **Server Frontend** (`\\.\pipe\BigBrother.Server.Frontend`) - Server frontend

The protocol uses **Type-Length-Value (TLV)** format for both requests and responses, with newline-delimited messages for easy debugging.

---

## Protocol Format

### Request Format

```
<command>\n
<arg1_len>\n<arg1_value>\n
<arg2_len>\n<arg2_value>\n
...\n
```

- First line: command name
- Following lines: TLV arguments (length on one line, value on next line)
- Empty line terminates the request

**Example - `APPROVE:username` (old format) becomes:**
```
APPROVE\n
8\n
username\n
\n
```

---

### Response Format

```
<status>\n
[<data_len>\n<data_value>\n]...
\n
```

- First line: status (`OK` or `ERROR`)
- For `OK`: optional data lines in TLV format
- For `ERROR`: error message in TLV format
- Empty line terminates the response

**Success Example (no data):**
```
OK\n
\n
```

**Success Example (with data - `GET_WHITELISTS`):**
```
OK\n
7\n
whitelist1\n
3\n
5\n
\n
```

**Error Example:**
```
ERROR\n
18\n
Missing whitelist name\n
\n
```

---

## TLV Format

Each TLV argument/value uses:
```
<length>\n
<value>\n
```

- `<length>`: Decimal string representing the length of `<value>`
- `<value>`: The actual value (can contain any characters, including `:`, newlines are handled by the length prefix)
- Newline after both length and value for debugging purposes

---

## Commands

### Client Backend (`\\.\pipe\BigBrother.Client.Backend`)

Used by the client frontend, backend command-line tool and backend-owned update
preparation worker. See [client backend architecture](CLIENT-BACKEND.md).

| Command | Arguments | Response Data | Description |
|---------|-----------|---------------|-------------|
| `GET_STATUS` | none | Name, IP, firewall status, backend status, whitelist revision, PID, server reachability, subscription status, filtration flag, local blacklist flag, server blacklist flag | The backend status is `starting` during its initial firewall restart and `running` when ready. The final field is `0`, `1`, or `unknown`. Older backends omit one or both blacklist fields |
| `SET_PROCESS_BLACKLIST_ENABLED` | `0` or `1` | none | Persist the blacklist preference for this device |
| `GET_PROCESS_BLACKLIST` | none | One normalized rule per field | Read this subscription’s latest rule list, including when paused. An empty OK means the list is empty. ERROR means it is unavailable |
| `GET_WHITELIST` | none | Whitelist entries (one per line) | Get current whitelist |
| `RESTART_CLIENT` | none | none | Restart the backend service and start the firewall with the new backend process |
| `PING` | none | none | Ping the client |
| `GET_LOG_PATH` | none | `LOG_PATH:<client_log>\|<firewall_log>` | Get log file paths |
| START_FIREWALL / STOP_FIREWALL / RESTART_FIREWALL | none | none | Control the firewall independently while the backend is running |
| SET_WHITELIST | whitelist text | none | Replace firewall rules through the backend |
| READ_LOG | client or firewall, decimal offset, previous file identity (empty initially) | identity, next offset, file length, hex bytes | At most 64 KiB; offset -1 starts within the last 512 KiB; replacement/truncation resets the cursor |
| INSTALL_CLIENT_UPDATE | approved update metadata JSON | none | Launch one backend-owned preparation worker in the requesting user's session |
| GET_APPROVED_UPDATE | none | approved metadata JSON | Restricted to the worker launched by INSTALL_CLIENT_UPDATE |
| `GET_CLIENT_UPDATE` | none | One JSON metadata value, or no data | Explicitly request the server update reference and release notes; never execute a shared file |
| `GET_DEVICE_KEY_FINGERPRINT` | none | Public key SHA-256, or empty before key creation | Read the local uncompressed P-256 point fingerprint through the protected administrator pipe |
| `GET_SAVED_SERVER_FINGERPRINT` | none | saved SHA-256 fingerprint, or empty if unset | Read the persisted pin locally without connecting to the server or changing trust |
| `INSPECT_SERVER_CERTIFICATE` | none | address, port, saved pin, observed SHA-256 fingerprint | Inspect the configured server with TLS only; no credentials are sent and trust is unchanged |
| `UPDATE_SERVER_FINGERPRINT` | address, port, original pin, verified fingerprint | none | Recheck the peer and saved endpoint/pin, then persist the verified replacement; reject stale inspections |
| `GET_IPV6_BLOCK` | none | `0` or `1` | Get the persisted IPv6 blocking preference (default `1`) |
| `SET_IPV6_BLOCK` | `0` or `1` | none | Apply and persist the blanket IPv6 block. On updated firewalls 0 selects whitelist filtering |

The IPv6 preference is stored in `config.ini` under `[filtration] block_ipv6`.
It applies only while filtration is enabled and survives client/firewall restarts.
If the firewall is stopped when the preference is saved, it is applied on startup.
Managed proxy mode keeps IPv6 blocked. Earlier firewalls may pass IPv6 unchecked when the block is disabled.
Upgrade all target clients before using [IPv6 rules](CLIENT-BACKEND.md#ipv6-destination-filtering).
`canSetIpv6Block` reports toggle support only.

---

### Server backend (TLS over TCP)

Used by Big Brother clients to communicate with the server.

| Command | Arguments | Response Data | Description |
|---------|-----------|---------------|-------------|
| `GET_WHITELIST` | `username` | Whitelist entries | Get user's whitelist entries |
| `REGISTER` | Name, optional reported IP and P-256 public key | none | Submit a pending registration |
| `CONNECT` | `name` | none | Connect user |
| `DISCONNECT` | `name` | none | Disconnect user |
| `REFRESH` | `name` | none | Refresh connection TTL |
| `GET_STATUS` | none | Empty OK | Public health check. Administrators can read uptime and connections through frontend IPC. |
| `GET_CLIENT_UPDATE` | `username`, `token` | One JSON metadata value, or no data | Get the small update reference without notes for legacy clients |
| `GET_PROCESS_BLACKLIST_STATE` | `username`, `token` | Global flag (`0` or `1`), then one normalized rule per field | Return the configured switch and rules even when blocking is off |
| `GET_CLIENT_UPDATE_DETAILS` | `username`, `token` | One JSON metadata value, or no data | Get the compatible historic update reference and structured release notes over pinned TLS |
| `GET_CLIENT_UPDATE_V2` | `username`, `token` | One JSON metadata value, or no data | Get the current release for inventory-aware updaters |
| `GET_CLIENT_SETUP_UPDATE` | `username`, `token` | One JSON metadata value, or no data | Get full Client Setup for the 2.2.1 migration bridge |
| `SUBSCRIBE` | `username`, `token` | Initial `OK`, then pushed events | Open an authenticated event subscription and send client heartbeats |

The client-facing `GET_PROCESS_BLACKLIST` takes username and token and returns
one normalized executable rule per TLV field. An empty policy or a disabled global
switch returns an empty OK response. Clients that fall back to this legacy command
can infer an enabled server switch from a nonempty reply. An empty reply stops
enforcement and leaves the server switch and configured list unknown.
A local administrator uses `SAVE_PROCESS_BLACKLIST` (one source line per
argument) and `GET_PROCESS_BLACKLIST` (no arguments) on the server frontend
pipe. The editor reads back the original source, including comments and default
priorities. On the same pipe, `GET_PROCESS_BLACKLIST_ENABLED` returns one
`0` or `1` field. `SET_PROCESS_BLACKLIST_ENABLED` accepts one such field,
persists the global switch, and signals clients with `PROCESS_BLACKLIST_CHANGED`.
Switching enforcement off preserves the source. A successful save replaces the complete list in SQLite and publishes
`PROCESS_BLACKLIST_CHANGED`. Invalid input leaves the existing list active.

A bare executable basename blocks, and `!` permits a matching executable.
A single trailing stem wildcard such as `game*.exe` matches a nonempty literal
prefix followed by zero or more characters before `.exe`. Matching ignores case.
The shared whitelist priority syntax applies. The highest matching priority wins
and exceptions win ties. Both source and expanded rules are limited to 8 KiB.

On an authenticated client subscription, a heartbeat is either `K\n` (legacy)
or one line of `POLICY <json>\n`. Policy JSON requires `whitelistRevision`
(64 lowercase SHA-256 hex characters, or empty when rules cannot be read),
`filtrationEnabled` (the effective firewall state) and `blockIpv6` (the saved
client preference); both flags are JSON booleans. Optional `canSetIpv6Block`
advertises support for targeted server control and defaults to `false` for older
clients. Clients report immediately
after initial synchronization and every ten seconds. The server revalidates the
subscription token before accepting each heartbeat and records its receipt time.
Reports belong to the authenticated client and are discarded on disconnection.
Changed reports publish `CLIENT_POLICY_CHANGED` with `name` so the administrator
frontend can refresh without waiting for its timer; identical reports only renew
activity and connection lifetime.

Each subscription receives the entire success frame before its first event.
The administrator pipe receives registration, presence and policy reports.
Authenticated clients receive global policy and publication changes. Approval and
IPv6 preference events go to the named client. A full event queue or stalled write
closes that subscription so the consumer reconnects and reloads current state.

Control requests allow up to 64 fields and 4 MiB of values by default. Bulk
list edits, preset saves, activation, timer reset and user deletion allow up to
65,536 fields and 16 MiB. A single value must fit below 4 MiB. Update
publications allow one field of up to 128 KiB, or 512 KiB for a bundle.
Replies allow up to 65,536 fields and 16 MiB. The server bounds an ordinary
response write to ten seconds. The desktop command client cancels an incomplete
exchange after ten seconds and opens a fresh pipe for the next operation.

Subscriptions belong to a connection session. `SUBSCRIBE` establishes a session
when needed; disconnect, expiry, user deletion and shutdown close its event
streams. Heartbeats and cleanup from an older session cannot refresh or delete a
replacement session. An administrator's `DISCONNECT` sends a final targeted
`CLIENT_DISCONNECTED` event with `name`, then closes the stream (with a one-second
write deadline for stalled subscribers). Updated clients mark themselves offline
and pause automatic reconnect until an explicit client `CONNECT` or daemon
restart. A manual client disconnect also pauses reconnect; an unexpected network
failure continues to use automatic retry. Deploy both updated daemons for this
behavior.

Whitelist source text accepts a standalone `[N]` as its first non-comment, nonempty entry to set a default priority. An inline `[N]rule` prefix overrides that default for one rule; the prefix precedes `!` for exclusions. Priorities range from 0 to 2147483647; an omitted declaration means 0. Source order and the declaration are preserved by `SAVE_WHITELIST` / `GET_WHITELIST` on the administrator pipe, and declarations are excluded from rule counts.

IPv6 literals use brackets, with a port selector outside the closing bracket. For example, `[10]![2001:db8::1]:443` is a priority-10 exclusion. The server normalizes equivalent IPv6 spellings for composition and keeps the original source text for editing.

The server resolves defaults independently for each source whitelist before composition. Client downloads and firewall readback contain only rules with effective priorities: nonzero priorities use `[N]rule`, zero priorities have no prefix, and default declarations are omitted. The firewall compares matching host/IP and destination-port rules by priority; an exclusion wins at equal priority. Exact allow/exclusion pairs remain in the composition for matching; conflict metadata includes `allowedPriority` / `excludedPriority` (omitted when zero). Priority changes are included in whitelist revisions and apply to existing DNS-to-IP associations.

The revision hashes the firewall's actual rules: trim whitespace, lowercase
ASCII, remove empty/comment lines, deduplicate, sort bytewise and hash each rule
followed by `\n`. Exception rules retain `!`. The empty whitelist has the SHA-256
digest of an empty byte sequence. The server compares this with the revision of
its composed active rules; downloading a whitelist alone does not acknowledge it.

An administrator can request a fresh check with `SYNC_WHITELISTS`. The server
composes the saved active lists once and publishes `WHITELIST_SYNC_REQUESTED`
with `revision` (the SHA-256 digest). Updated clients read the firewall's current
rules again; matching clients send a policy report without downloading anything.
Clients with mismatched or unreadable rules invalidate their last-download cache,
fetch the current server whitelist and replace the firewall rules. Failed fetches
or applications retain the existing rules and retry on the local health timer.
An empty composition is also applied when needed. Clients immediately report
their actual policy after handling the event. Older clients ignore this event;
deploy updated client daemons to enable manual repair.

---

### Server Frontend (`\\.\pipe\BigBrother.Server.Frontend`)

The server frontend uses this local pipe to manage the server. The administrator pipe also accepts [BigBrother Operators](INSTALLERS.md#server-operators) with limited pipe read and write rights. Operators have full application management privileges. Windows checks membership on each connection.

The server's persisted `firewall_public_enabled` setting defaults to `1` when absent,
including existing databases. At startup, both its TCP and UDP discovery firewall
rules use all profiles when enabled, or Private/Domain when disabled. Discovery
remains limited to `LocalSubnet`. Port and profile changes require a server restart.

| Command | Arguments | Response Data | Description |
|---------|-----------|---------------|-------------|
| `GET_PUBLICATION_VERIFICATION` | none | 0 or 1 | Read the server GitHub verification preference |
| `SET_PUBLICATION_VERIFICATION` | enabled (0/1) | none | Change only `VerifyServerPublication` through the backend |
| `GET_ACTIVE_WHITELIST` | none | Active whitelist name | Get active whitelist |
| `SET_ACTIVE_WHITELIST` | `name` | none | Set active whitelist |
| `GET_SERVER_STATUS` | none | none | Check if server is running |
| `GET_FIREWALL_PUBLIC` | none | 0/1 | Read Public-profile firewall access (default 1) |
| `SET_FIREWALL_PUBLIC` | enabled (0/1) | none | Persist Public-profile access for the next server start; administrator pipe only |
| `APPROVE` | `name`, optional registration ID | none | Approve a new device. Existing names or addresses require administrator review. |
| `GET_REPLACEMENT_TARGET` | Registered name | Name, stored address, key fingerprint, revision | Review the existing device |
| `REPLACE_REGISTRATION` | Name, registration ID, target revision | none | Replace a same-name device after explicit review |
| `REJECT` | `name`, optional registration ID | none | Reject pending user |
| `DISCONNECT` | `name` | none | Disconnect a user |
| `DELETE_USERS` | `name` | none | Delete user(s) |
| `CHANGE_NAME` | `oldName`, `newName` | none | Change user name |
| `GET_CLIENTS` | none | `name:addr:status` lines | Get connected clients |
| `GET_CLIENTS_DETAILS` | none | One JSON array | Get connected clients with policy reports and activity timestamps |
| `GET_REGISTERED_USERS` | none | One JSON array of `name`/`address` objects | List all registered users, including offline users, through the administrator pipe; credentials are excluded |
| `SET_CLIENT_IPV6_BLOCK` | `name`, `0` or `1` | none | Request a persisted IPv6 blocking preference for a connected client supporting remote control |
| `GET_PENDING` | optional `registration-ids` or `identity-details` | `name:addr:unix_time` lines or versioned registration fields | Get pending users |
| `GET_WHITELISTS` | none | `name:count:active` lines | Get all regular and temporary whitelists (legacy response) |
| `GET_WHITELISTS_DETAILS` | none | JSON array | Get names, active flags, parsed rule counts (`entryCount`, including inherited rules, optional on older servers) and optional `temporary` timer metadata (`durationSeconds`, `remainingSeconds`, `autoDelete`) |
| `CREATE_TEMPORARY_WHITELIST` | name, durationSeconds, autoDelete (0/1) | OK | Create an inactive temporary whitelist with a positive duration |
| `UPDATE_WHITELIST_TIMER` | name, durationSeconds, remainingSeconds or `unchanged`, autoDelete (0/1) | OK | Apply the initial-duration delta to remaining time, or set remaining time explicitly; zero expires immediately |
| `RESET_WHITELIST_TIMERS` | one or more names | OK | Reset temporary countdowns to their initial durations without changing activity |
| `GET_SAVE_TEMPORARY_WHITELIST_STATE` | none | 0/1 | Read shutdown-state persistence preference (default 0) |
| `SET_SAVE_TEMPORARY_WHITELIST_STATE` | enabled (0/1) | OK | Save or discard temporary activity/countdown snapshots at backend shutdown |
| `GET_WHITELIST` | `name` | Entry values (one per line) | Get whitelist entries |
| `CREATE_WHITELIST` | `name` | none | Create new whitelist |
| `DELETE_WHITELIST` | `name` | none | Delete whitelist |
| `RENAME_WHITELIST` | `oldName`, `newName` | none | Rename whitelist |
| `SAVE_WHITELIST` | `name` + entries | none | Save/replace whitelist entries |
| `EDIT_WHITELIST` | mode, original name, new name, entries | none | Atomically create or rename a list and replace its rules. Mode is `edit`, `create` or `temporary`. Creation uses an empty original name. Temporary lists start paused at 900 seconds. |
| `SYNC_WHITELISTS` | none | none | Broadcast the saved composed whitelist revision for clients to check and repair differences |
| `GET_CLIENT_UPDATE` | none | One JSON metadata value, or no data | Read the published client update |
| `SET_CLIENT_UPDATE` | Legacy JSON metadata, or an empty string | none | Publish a single legacy reference or withdraw the entire publication |
| `SET_CLIENT_UPDATE_BUNDLE` | One JSON value containing the release and its three compatibility references | none | Validate and persist all four references together, then broadcast `CLIENT_UPDATE_CHANGED` |

Each `GET_CLIENTS_DETAILS` object contains `name`, `address`, `lastActivity`
(RFC 3339 timestamp), `policy` (the reported object above, or `null` before the
first report), and `whitelistCurrent` (`true`/`false`, or `null` when no revision
is available). The frontend converts timestamps to local time. Structured fields
preserve colons in client names and IPv6 addresses. `GET_CLIENTS` remains available
for older frontends.

The frontend combines `GET_REGISTERED_USERS`, live client details and pending
registrations for «Все пользователи». Registered users retain their row identity
and selection across connection changes; offline policy/activity is unknown.
Pending registrations remain distinct even when their name matches a registered
user. The registry command is unavailable to remote TCP clients.

`SET_CLIENT_IPV6_BLOCK` is restricted to the administrator pipe. It publishes
`CLIENT_IPV6_BLOCK_CHANGED` with `name` and `enabled` (`0`/`1`) to the named client and administrator pipe. The target persists the preference with the
same operation used by its settings UI, applies it when the firewall is
available, and immediately reports its actual policy even if saving failed.
`OK` acknowledges queuing the request; it does not change the cached client
report. The frontend waits up to twelve seconds for the reported preference to
match before logging success, otherwise reports an error. Disconnected clients
and clients without `canSetIpv6Block` are rejected.

Signed update metadata contains `version`, `file`, `location`, `size`, `sha256`, `signature` and
optional `release_notes`. Notes contain a selected changelog `version` and
`sections`, each with a `kind` and string `items` array. Complete metadata is
limited to 128 KiB; the legacy response remains below 8 KiB and omits notes.
The client backend requests `GET_CLIENT_UPDATE_V2`. On an explicit unknown-command
reply it tries `GET_CLIENT_UPDATE_DETAILS`, then `GET_CLIENT_UPDATE` if needed.

A format-3 publication contains the primary Update, `publication_format: 3` and a required UNC `bundle_source`. The adjacent `BB-<24 hex digits>` directory holds one executable. The administrator uses `SET_CLIENT_UPDATE_BUNDLE`. Only `GET_CLIENT_UPDATE_V2` receives this manifest. For key rotation, the format-3 index signature file and package signature field contain one to four period-separated base64 signatures. Each verifier checks against its local key.

A historical format-2 publication adds `publication_format: 2`, `legacy_bridge` (2.2.1 Update),
`legacy_setup` (the target version's full Client Setup), and `inventory_bridge`
(3.0.1 Update) to the current Update metadata. Each companion has its own complete
metadata. Only the administrator pipe accepts a bundle. For a single-file
publication the optional administrator field `bundle_source` holds the original
UNC path to the `.bbupdate` file. All four executable locations must share the
same adjacent `BB-<24 hex digits>` directory. The administrator's
`GET_CLIENT_UPDATE` returns the source path with the primary package.
Clients only receive executable metadata. Each authenticated client
request receives a single reference, with the selected artifact's size and SHA-256.
Older clients do not report their version. The server initially offers them the
2.2.1 bridge. A process blacklist request from the same authenticated, subscribed
peer identifies the 13-file updater used in 3.0.0, which receives 3.0.1 instead.
The server discards this observation when the subscription ends. The 2.2.1 bridge
requests full Setup explicitly. All checks use the client's installed version
before offering an update. The server stores references without opening
`location`. See
[CLIENT-UPDATES.md](CLIENT-UPDATES.md) for package publication and local recovery.

---

## Implementation Notes

### Reading Responses (Client Side)

1. Read first line → status
2. If status is `ERROR`, read one TLV (error message), then empty line
3. If status is `OK`, keep reading TLV lines until empty line

### Writing Requests (Client Side)

1. Write command name + newline
2. For each argument: write length + newline, then value + newline
3. Write empty line to terminate request

### Newline Delimiter

All lines are terminated with `\n` (newline) for:
- Easy debugging with tools like `netcat`
- Simple parsing with `ReadLine()` / `bufio.Scanner`
- Clear visual separation between TLV components

---

## Error Handling

All errors return:
```
ERROR\n
<msg_len>\n<error_message>\n
\n
```

Common error messages:
- `Missing name`
- `Missing whitelist name`
- `Invalid format, use: COMMAND:arg1:arg2`
- `unknown command: <cmd>`
- `Invalid TLV format`
- `TLV length mismatch`

---

## Transport security (client <-> server)

The client<->server TCP channel (:1984) is **TLS 1.2+**:

- The server listener presents a self-signed EC certificate (generated on first run,
  stored under the data directory in `tls/`).
- An administrator verifies the server certificate SHA-256 through an independent
  channel and saves the pin under `[server] fingerprint` in `config.ini`.
  Normal connections and registration require that saved pin. Certificate inspection
  can run before enrollment. Existing saved pins remain usable.
- The client authenticates itself with a **per-user token** sent with every
  authenticated command (`CONNECT`, `DISCONNECT`, `REFRESH`, `GET_WHITELIST`,
  `SUBSCRIBE`). `REGISTER` stays open for onboarding.

### Token bootstrap (no manual configuration)

1. The client generates a persistent ECDSA-P256 identity key and sends its public
   key with `REGISTER` (`name`, `ip`, `sign_public_hex`). The server binds it at
   approval. Approval saves the identity and its token in one transaction. If storage
   fails, the pending registration remains available for retry until it expires.
   A concurrent decision on the same registration returns an error. Current
   frontends request `GET_PENDING identity-details`. After the response marker,
   each row contains name, reported address, Unix creation time, request ID, observed
   peer IP, and SHA-256 of the uncompressed SEC1 public key. An absent key has an
   empty fingerprint. Older clients may enroll without a key for manual token setup.
   Earlier frontends can still read the four-field `registration-ids` response.
   Passing the request ID to `APPROVE` or `REJECT` binds the decision to that request.
   Ordinary approval only creates a new record. Explicit replacement requires the
   existing name, a valid pending key, a matching request ID and the reviewed
   target revision. It rotates credentials and retains the device ID and policy.
   A conflict with another device's address requires resolving that conflict first.

   The queue holds 128 registrations, including up to eight per observed peer.
   The server accepts up to 128 registration attempts per minute, including up to
   twelve per observed peer. Requests expire after ten minutes. Names and addresses
   are limited to 128 bytes each. A supplied key must be a valid P-256 point.
2. To fetch its token the client runs:
   - `GET_TOKEN_CHALLENGE <name>` → returns a single-use nonce (60s TTL).
   - `GET_TOKEN <name> <nonce> <signature_hex>` — the signature is ECDSA-P256/SHA-256
     over the raw bytes `name||nonce`, in DER ASN.1. Returns the token (or
     `NOT_SET` before approval).
3. `CONNECT`/`SUBSCRIBE` then proceed with the token.

### Resilience limits

- TCP listener caps concurrent connections (default 256) and rate-limits
  connections per source IP (default 10/s, burst 20).
- The event bus caps push subscribers (128); exceeding it returns an error.
- Discovery (UDP 42069) rate-limits responses per source (2/s).

Local pipes restrict access to SYSTEM, administrators and the owner. The server
frontend pipe additionally grants the installed operator group read and write
access without permission to create server pipe instances. The client backend
also checks the peer executable name against the client GUI, backend command-line
executable and BigBrother Installer. The installer
can query updates and status, control the firewall, and read or write offline
filtering, web inspection and notification preferences. The name check alone
does not authenticate a binary. The firewall additionally verifies that the
peer PID belongs to the running BigBrother Client service. All three local pipes
reject remote clients. New requests are rejected during backend shutdown.

---

## Version History

| Version | Date | Changes |
|--------|------|---------|
| 1.0 | 2026-05-06 | Initial protocol specification with TLV format |


### Verified certificate rotation

The server administrator pipe supports `GET_CERTIFICATE_FINGERPRINT`, returning the SHA-256 fingerprint of the leaf certificate configured on the running TCP listener. Server settings display/copy this value. Replacing files on disk does not change the running value until restart.

Obtain the replacement fingerprint from server settings through a trusted channel, inspect the saved endpoint in client settings, and explicitly apply the independently verified matching value. Inspection uses a TLS handshake without application commands and never writes a pin. Acceptance probes again, verifies the supplied fingerprint, rejects endpoint/pin changes, and writes the new pin atomically. Existing subscriptions reconnect after a successful pin update. Never clear a pin simply to accept an unexpected certificate.
