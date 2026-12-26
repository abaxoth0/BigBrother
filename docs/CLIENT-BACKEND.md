# Client backend

The Control Center (`BigBrother Client Daemon.exe`) owns the server session,
settings, policy delivery, notifications, local controls, log access and update preparation.
Windows Service Control Manager (SCM) starts each controller in its own process.

| Role | Windows service | Supervised programs |
| --- | --- | --- |
| Control Center | `BigBrother Client` | Notification helper and update preparation |
| Enforcement | `BigBrother Firewall` | `BigBrother Firewall Worker.exe` and per-session `BigBrother Process Monitor.exe` |
| Infrastructure | `BigBrother Web Proxy` | `BigBrother Web Proxy Worker.exe` when managed HTTPS is configured |

~~~mermaid
flowchart LR
    GUI[Frontend and CLI] <--> Hub[Control Center]
    Hub <--> Server[Server backend]
    Hub -->|desired state| Enforcement
    Enforcement --> Firewall[Packet worker]
    Enforcement --> Monitor[Process monitors]
    Hub <-->|policy and status| Firewall
    Setup[Client Setup] -->|managed HTTPS| Infrastructure
    Infrastructure --> Proxy[Web proxy worker]
    Proxy -->|destination check| Firewall
    Hub --> Notifications[Notification helper]
    Hub --> Updates[Update preparation worker]
~~~

Service names and image paths stay stable across upgrades. The common service loop
lives in `app/client/controllers`. Infrastructure follows the existing managed HTTPS
installation settings and stays independent of backend restarts. DNS learning and
direct web inspection remain part of the packet worker. This layout adds no separate
DNS server, device controls or monitoring services.

## Startup and recovery

The frontend opens without starting or requiring the backend service. It shows
the disconnected state while the backend is stopped or unavailable and reconnects
when the backend becomes available. The main control panel has separate
Start/Stop/Restart controls for **Клиентская служба** (`BigBrother Client`) and
**Firewall**. Backend controls use Windows Service Control Manager and remain
available without IPC. Firewall controls send requests through the running
backend. Operations disable conflicting controls until completion and status
refresh, with errors shown in the log. Command-line operations require a running
backend and use its pipe. An ordinary backend start synchronizes firewall policy
even while offline. A manual stop lasts until a firewall Start/Restart request or
the next ordinary backend start. Signed updates preserve the manual stop.

Client Setup defaults the backend and Enforcement to Automatic and permits Manual
startup for either. Each normal backend start requests the packet worker. Using
**Firewall → Stop** leaves Enforcement and the process monitors running. Use
the client controls for a lasting stop within the current backend session. The
Control Center checks for a lost Enforcement service every five seconds and
restarts it with the current preferences. Enforcement watches that specific
backend process and releases its workers on shutdown or a crash. The frontend
can stay open. Notification and update preparation processes follow the backend.

The Control Center creates a restricted, versioned shared memory mapping scoped
to its process ID before reporting Running. It writes the desired packet worker
state and effective process policy. Enforcement acknowledges packet readiness
and the applied policy revision separately. Session reconciliation runs on its
own thread so a slow packet worker cannot delay an application policy change.

Each controller starts its network worker in a single-process Windows job.
Closing the job terminates the child if the controller dies. Each launch gets
private readiness and stop events. A failed worker is retried with exponential
backoff from 500 ms to 30 seconds. Initial proxy startup fails if the listener
cannot start. Check the Windows Application log for controller warnings.

SCM Running describes the controller. Check the firewall through client status,
which pings the packet worker. It signals readiness after initializing its local
pipe and WinDivert driver. On a worker replacement the backend restores the
latest authenticated session rules and schedules another server check. A missing worker cannot filter traffic.

## Packet policy

A failed reload of `whitelist.txt` preserves the previously loaded rules and DNS caches. Restore file access and retry Reload. Saving an intentionally empty file and reloading clears the rules.

The firewall applies IPv4 destination policy to the LAN and internet. Bootstrap traffic includes DHCP broadcasts and renewals to the adapter's DHCP server, DNS on the adapter's configured resolvers, and BigBrother discovery on the local link. Applications that use TCP socket pairs for internal communication can connect over `127.0.0.1` or, when IPv6 whitelist mode is enabled, `::1` when Windows identifies the same owner at both ends. The backend can connect to its configured management endpoint. SCM identity and the Windows TCP endpoint table authenticate the management flow. Add a numeric IPv4 address and destination port for each additional LAN service, including SMB update shares.

Activation imports exact domain rules from the Windows DNS cache. If a name has no cached answer, the firewall asks the Windows DNS resolver in the background. The firewall keeps unexpired DNS associations for current rules across filtration pauses and logs the lookup result for each exact name. For live DNS it matches a reply to the outstanding query, interface, resolver, socket and transaction, then learns only IN A and AAAA answers belonging to the queried name or its validated CNAME chain. Packet-mode hostname rules authorize resolved addresses, including services sharing those addresses. Wildcard rules in packet mode start learning when a matching lookup is observed.

For HTTPS clients that check certificate revocation online, add the hostname and port of the certificate issuer’s CRL or OCSP endpoint to the direct-mode policy.

When the managed web proxy is enabled and filtration is active, domain rules apply to the hostname and IPv4 endpoint supplied by the proxy for each request. The firewall checks the proxy worker that owns each upstream TCP flow. Ordinary applications reach the proxy at `127.0.0.1:28194`. Direct network exceptions require a numeric IPv4 rule with an explicit destination port. Direct connections to ports 80 and 443 and outbound IPv6 are blocked in this mode. The verified proxy worker may only use the firewall pipe's read-only `CHECK_WEB_DESTINATION` request.

The backend keeps the current session's rules in memory even if a packet
worker is stopped. Start and Restart wait for the worker to accept those rules,
including an intentionally empty list. The backend drops that copy on disconnect.
When offline with fallback disabled, it reapplies the empty whitelist before
refreshing filtration. Shutdown cancels unfinished pipe requests and unread
responses before joining their handlers.

The separately staged updater runs independently so it can stop and replace the
backend itself. It restores the previous backend running state after installation
or rollback. A one-time service argument preserves an intentionally stopped packet worker.
Normal frontend startup checks for an interrupted update before opening the main
window, so recovery also works when the backend cannot start.

[BigBrother Installer](CLIENT-UPDATES.md) can also stage a local signed update without contacting the backend. The incoming release supplies the installation and recovery engine.

## Application process blacklist

The client backend fetches the server's process policy when its authenticated
subscription opens or receives a change event. A periodic refresh repairs a
missed event. A failed fetch retains the previous policy within that subscription.
The server returns its global switch and normalized rules together, including when
blocking is paused. The client frontend reads this snapshot through the backend
pipe. Disconnecting clears the snapshot. The client control panel has a separate
switch stored in `config.ini` under `[process_monitor] enabled`. Both switches
default to enabled. Turning off the local switch stops this client’s monitors. Enforcement resumes when both
switches are enabled and the connected server supplies matching rules.
An empty list disables enforcement. Ending the subscription or stopping the
backend releases its monitors. Reconnection starts with a fresh policy.

When both switches are on, Enforcement forwards the effective rules through a
read-only channel for interactive users. Each running monitor opens a read-only view, validates the UTF-8
rules and switches to the new blacklist before its next scan. Invalid updates
leave the monitor's last valid rules in use. A nonempty update reaches existing
instances without restarting them.

Enforcement runs as LocalSystem and launches `BigBrother Process Monitor.exe`
with the interactive user's non-elevated token and a separate Windows job for
each active console or RDP session. The monitor scans once a second and checks
the opened process's executable name, user, session, elevation and critical
status before terminating a match. The firewall and client frontend can be
closed. Rules stay in memory for the lifetime of the server subscription.

## Code

The backend uses ordinary C++20 headers and translation units, without C++
language modules. Both Debug and Release use -Wall -Wextra -std=c++20.
Shared logging/encoding utilities and vendored mbedTLS remain C libraries.
The C++ runtime is linked statically.

Hub routes commands to CommandModule implementations. FirewallModule owns
firewall commands, service operations and the firewall wire adapter. LogsModule
reads bounded binary chunks, reporting file identities and offsets to detect
replacement and truncation. UpdatesModule launches a preparation worker in the
requester's Windows session and restricts approved metadata to that process.
Client settings saves acknowledge each field after its configuration write succeeds.
The backend flushes an administrator/SYSTEM-only temporary file before replacing
`config.ini`. Failed writes preserve the previous file. Failed fields stay
editable in the frontend and can be retried. The fallback whitelist preference
is saved in `[filtration] fallback_whitelist` and defaults to enabled.

Server/session and configuration operations remain behind the backend pipe.

A future client application needs its adapter and command handler added as a
module in Hub. Its frontend should know only backend commands. There is no
generic application registration or plugin protocol. The firewall pipe accepts
the current backend and a restricted destination check from the managed proxy worker.
Peers identify network workers by the running SCM controller and membership in
its private job. The backend pipe retains its
privileged DACL and GUI/command-line executable checks.

The existing status, whitelist, reload, set, register, connect, disconnect,
refresh, change-name and whoami CLI commands now use the backend pipe.
start-firewall, stop-firewall and restart-firewall provide explicit controls.
The -d option runs a console backend for development; installed dependent
applications use the Windows service lifecycle.

### TLS dependency inventory

The Windows client statically links Mbed TLS 3.6.8 from the upstream source release. The vendored `include/`, `library/` and license are upstream files. The archive SHA-256 is `bc54b818e87f49c0b3281dd85d24adaede0e63b4e822e3fbd49c005a38b9595b`. Verify this against the release asset before updating these directories. [Upstream archive](https://github.com/Mbed-TLS/mbedtls/releases/tag/mbedtls-3.6.8)

The MinGW x64 build uses the default `mbedtls_config.h` and every `library/*.c` translation unit except ARM-specific `aesce.c` (108 objects at this version). The application selects TLS 1.2 client mode and pins the SHA-256 fingerprint of the peer certificate. For this x64 TLS 1.2 client, review fixes to certificate parsing, the TLS handshake and x86 AES-NI (including the 3.6.4 changes). TLS 1.3 and server-only advisory paths are outside the configured connection mode. The TLS 1.2 renegotiation advisories involving variable buffers require `MBEDTLS_SSL_VARIABLE_BUFFER_LENGTH`, disabled in this build. The ECJPAKE key exchange is also disabled. The library still includes cryptographic primitives used across those modes, so take upstream maintenance updates as complete releases. [Upstream change history](https://github.com/Mbed-TLS/mbedtls/blob/mbedtls-3.6.8/ChangeLog)

Rebuild both client configurations, run `certificate-test-build`, then run the certificate-state executable and `tests/certificate_probe_test.py` against local TLS fixtures. Exercise old and new peers before publication. Qualify the 4.1 LTS migration before 3.6 support ends on 28 March 2027. [Upstream support window](https://github.com/Mbed-TLS/mbedtls/releases/tag/mbedtls-3.6.8)

## Verification

See the [Windows 10 controller and updater test results](qualification/client-controllers.md)
for the installed-service checks and remaining compatibility limits.

~~~sh
make -C app/process-monitor debug test-build
make -C app/client/backend debug regression-build lifecycle-test-build
make -C app/client/backend release
make -C app/firewall debug test-build lifetime-test-build
python3 app/client/backend/tests/run_tests.py
python3 app/client/backend/tests/run_tests.py --lifecycle-only
dotnet run --project app/client/frontend.tests/BigBrother.Client.Certificate.Tests.csproj
dotnet run --project app/client/updates.tests/BigBrother.Client.Updates.Tests.csproj
dotnet run --project lib/cs/BigBrother.Frontend.Shared.Tests/BigBrother.Frontend.Shared.Tests.csproj
~~~

Run `app/process-monitor/build/test.exe` for matcher tests. On native Windows,
run `enforcement-test.exe` beside the monitor in an interactive desktop session to
exercise real process termination and exceptions using two disposable test processes.
Under Wine, use `enforcement-test.exe --updates-only` to run the live-update
fixture with both test processes exempt. Full enforcement uses a Windows
critical-process query unavailable in Wine.

The lifecycle fixture creates all three client services. Run it only in an
isolated Wine prefix without an installed client. The default prefix is /tmp/bigbrother-client-tests-wine; WINEPREFIX
overrides it. It runs the real backend and both controllers with simulated network
workers, checks independent proxy lifetime and crash recovery, exercises normal
and paused startup, explicit controls and backend restart,
then checks normal-stop and process-termination cascades. Packet and TLS tests
remain separate. Actual WinDivert driver operation requires Windows.

The WPF regression project tests broker-backed history loading and UI
responsiveness alongside existing frontend checks, including offline service controls,
backend/firewall command routing and control-panel layout at supported font sizes.
On an interactive Windows desktop it also checks copying selected history and live
log rows, including recovery from a short clipboard lock and feedback for a persistent lock.

UDP discovery uses the responding interface address and the advertised TCP port. If broadcasts are unavailable, enter the endpoint in the client server settings and verify the certificate using the normal trust workflow. The session supervisor closes monitor jobs for disconnected desktops and recreates them when their sessions become active again.


## IPv6 destination filtering

While filtering is active, `[filtration] block_ipv6=1` (the default) blocks outgoing IPv6. Clearing the client checkbox or disabling the blanket block from the server selects **whitelist enforcement** (`block_ipv6=0`). The client saves this preference across restarts. The firewall reads it before resolving the first hostname rules. A missing or invalid setting keeps the block enabled. Managed HTTPS proxy mode continues to block IPv6. Pausing filtering lets both families through.

Upgrade the firewall on every target machine before disabling the block or publishing IPv6 rules. Older versions can allow unfiltered IPv6 or reject the entire mixed list. The server's remote-control capability flag only confirms support for changing the setting.

| Rule | Meaning |
| --- | --- |
| `[2001:db8::7]:443` | Allow that endpoint on port 443, including all sites sharing the address |
| `[fd42:bb::10]:{22\|8000-8010}` | Allow the listed ports on a private IPv6 address |
| `[20]![2001:db8::7]:443` | Exclude port 443 with priority 20 |
| `*.example.test:443` | Match names with A or AAAA records, subject to the selected inspection mode |

Enclose an IPv6 literal in brackets even without ports. The address is compared in binary. Zone identifiers, mapped IPv4 literals and CIDR ranges are unsupported. A link-local literal has no interface restriction. Port-qualified literal grants cover TCP and UDP. To limit access to specific sites on a shared address, use hostname rules with direct inspection.

The firewall supports IPv6 TCP, UDP and ICMPv6 directly following the base header. It drops outgoing fragments, extension headers and unsupported next headers during filtering. It allows host neighbor discovery and multicast DHCPv6 client requests on the local link and recognizes resolvers on their configured interfaces. This change covers filtered application traffic. BigBrother discovery, management and the managed proxy still use IPv4.

## Direct web hostname inspection

Fresh Client Setup installations use direct filtering by default. Setup writes `inspect_web_names=1` under `[filtration]` in `config/config.ini`. Repairs and signed updates preserve existing settings, including IP-only behavior for older installations with no key. Administrators can switch between direct and IP-only filtering in BigBrother Installer. The firewall reads this setting at startup. The client must have active network filtering. Offline tests also require an active fallback whitelist. Existing managed HTTPS proxy mode takes precedence.

When active, the firewall checks Internet-class DNS queries to configured IPv4 or IPv6 resolvers on UDP and TCP port 53. A name can resolve if at least one port is allowed by the current hostname rules. Exclusions win priority ties. For example, `*.example.test:{80|443}` with `!private.example.test:443` still permits DNS for HTTP on port 80. Adding an exclusion on 80 removes that last grant. IP-only rules and application exceptions do not grant DNS lookups. Account for dependencies such as authentication, update and content hosts before deploying a restrictive policy.

The firewall returns `REFUSED` for excluded or unlisted UDP questions. It retains the Firefox canary’s `NXDOMAIN` response. Excluded TCP questions are dropped and may time out. Replies must match a recent request to the configured resolver. An existing hosts entry, cached answer or application-managed encrypted resolver may avoid a new DNS transaction. A wildcard rule needs an observed DNS answer for the specific name. After switching policies, an application using an older cached address may need to resolve again.

In this mode, an IPv4 or IPv6 hostname grant on TCP 443 requires the TLS ClientHello's visible SNI to match both the active rules and an unexpired DNS answer for the actual destination. TCP 80 applies the same check to the Host field of each supported HTTP/1 GET or HEAD request. DNS expiry affects new TLS connections and new HTTP requests. An admitted TLS connection keeps its decision until a policy reset or flow expiration. The firewall holds incomplete headers before forwarding them. Eligible applications use their own sockets and TLS certificate verification. No browser extension or CA installation is required.

- Browsers can send a dummy ECH extension (GREASE) when the server offers ordinary TLS. For a ClientHello carrying the extension, the firewall requires a visible, valid outer SNI, an unexpired matching DNS answer and an exact hostname or `*.` suffix rule covering TCP 443. The DNS answer must belong to that specific hostname. A sibling on the same IP does not inherit the grant. Higher-priority exclusions and ties deny access. A quoted substring rule alone is insufficient. Missing SNI and malformed offers are denied.
- Real encrypted ClientHello (ECH) can put a different hostname inside the encrypted part. An exact or wildcard grant covering a shared ECH public name may cover multiple hidden sites. Only grant such a name when that scope is acceptable. Set `reject_ech=1` under `[filtration]` and restart the services to reject every ECH offer, including GREASE. This restores the original strict behavior and can prevent ordinary browsers from connecting. [RFC 9849 §§6.1–6.2](https://www.rfc-editor.org/rfc/rfc9849.html#section-6.2)
- [Managed browser policies](BROWSER-NAME-POLICY.md) can disable actual ECH on Chrome, Edge and Firefox and optionally select system DNS. This separate administrator action affects all users until reversed. The firewall does not change browser policies on startup.
- Hostname rules on UDP 443 deny HTTP/3. Clients that support TCP can retry there.
- The firewall sees the TLS handshake once. An encrypted HTTP/2 connection can subsequently carry requests for a second hostname on the same certificate. DNS refusal reduces reuse when a browser needs a fresh lookup. This mode cannot enforce a per-request HTTPS allowlist on that connection. [RFC 9113 §9.1.1](https://www.rfc-editor.org/rfc/rfc9113.html#section-9.1.1)
- Unsupported plaintext requests, including bodies, upgrades and pipelined header blocks, are denied. Outbound IPv4 fragments are blocked during direct inspection. Other ports use existing address rules. Use port-qualified website rules to restrict the intended service.
- An explicit IP-and-port grant permits the endpoint, including applicable UDP traffic. Limit those grants to services where every hostname at that endpoint is acceptable. New web connections are needed after policy replacement or a filtering pause.

### Standalone application exceptions

In direct inspection mode an administrator can give a specific Windows executable access to one IPv4 or IPv6 TCP endpoint. This can support a native application with a proprietary protocol or certificate pinning. Use an endpoint whose entire service is acceptable for that application. The exception covers the whole TCP connection, including any encrypted requests, and applies to all users who run that binary. It does not grant DNS resolution or remove access independently allowed by the general policy.

1. Install the executable and its dependencies in a protected directory under Program Files or Program Files (x86). Verify that standard users cannot replace the executable, change its directory or supply executable plug-ins. Avoid general-purpose browsers, interpreters and network relays.
2. Verify the trusted binary version and compute its digest with `(Get-FileHash -LiteralPath 'C:\Program Files\Vendor\Client.exe' -Algorithm SHA256).Hash`.
3. Add a section to the client's protected `config/config.ini`. Replace the example address, port, path and digest placeholder with the locally verified values. Use a separate key per grant. Restart the services to reload changes.

```ini
[application_tcp]
vendor=192.0.2.7:28691|C:\Program Files\Vendor\Client.exe|<64 hexadecimal SHA-256 digits>
```

For IPv6 use a bracketed global (`2000::/3`) or unique-local (`fc00::/7`) endpoint such as `[fd42:bb::10]:28691`. The blanket block takes precedence.

This optional section accepts up to 32 entries. Use a full, resolved local path under 260 characters. No loopback, multicast, wildcard or TCP port 53 grants are accepted. A malformed entry, inaccessible file or mismatched digest disables the entire section. Update the digest and restart the services after upgrading the approved application. Removing the section and restarting revokes these exceptions.

The firewall checks the actual socket owner, installed path, file identity and SHA-256 pin. A matching IP exclusion or a matching exclusion for a name already associated with that address disables the exception on its covered ports. Normal rules still apply. The exception is inactive in managed proxy mode. The check identifies the process owning the socket and cannot validate the runtime behavior of a trusted program.
