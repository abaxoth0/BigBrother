# Native code maintenance

The first-party C/C++ code lives in `app/firewall`, `app/client/backend`, `app/process-monitor`, `app/notifications`
and `lib/common`. Third-party code under `lib` and `app/firewall/include/third-party`
keeps its upstream style.

## clangd

From a Linux development environment with Python 3, Make and the MinGW-w64 GCC
C/C++ toolchain on `PATH`, generate the editor compilation database:

```sh
python3 scripts/compile_commands.py
```

The root `.clangd` uses this database for the client backend, process monitor, firewall,
notifications and shared native code. The generator reads debug build and test
commands from Make dry runs, including each target's language standard, include
paths, Windows defines and the current `VERSION`. It queries the installed MinGW
compilers for their system headers, so no checkout path, GCC version or editor
`--query-driver` option needs to be hardcoded. It does not compile the applications.
Third-party translation units are excluded so their build flags cannot be
mistakenly inferred for similarly named project headers such as `version.h`.

`build/compile_commands.json` contains local absolute paths and is ignored by Git.
Regenerate it after changing build flags, source lists, `VERSION`, the toolchain
or the checkout location, then restart clangd if diagnostics have not refreshed.
Run the generator once on each new checkout before opening native files.

Verify the setup with:

```sh
python3 -m unittest discover -s scripts/tests -p 'compile_commands_test.py'
clangd --check=app/client/backend/src/ipc_client.cpp --tweaks=none
clangd --check=app/firewall/src/firewall.c --tweaks=none
```

The `--tweaks=none` option skips clangd's refactoring self-tests while retaining
compiler diagnostics, indexing and other checks.

## Readability

Use the root `.clang-format` for files being cleaned up (clang-format 15 or newer,
which supports `InsertBraces`). It uses four-space indentation, attached braces,
explicit control-flow blocks and a 110-column limit while preserving include order.
Apply formatting to the files you change, keeping unrelated formatting out of
functional changes:

```sh
clang-format -i app/firewall/src/allowlist.c
clang-format --dry-run --Werror app/firewall/src/allowlist.c
```

Separate validation, parsing, resource acquisition and result construction with
blank lines. Review these boundaries manually: the formatter does not identify
logical groups. Keep an operation and its error check together, then leave a
blank line before the next step. For example, TLV readers separate the command,
field length, payload, separator and argument accumulation. Keep short functions
that perform one operation compact.

Extract a helper when a function mixes distinct operations, as with
port-expression parsing in `allowlist.c`. Keep ownership and failure cleanup easy
to trace; formatting changes should preserve behavior.

## Doxygen

Document shared interfaces at their declarations and internal functions beside
their definitions, including static and anonymous-namespace helpers. Include
return/error values, buffer sizes, ownership, byte order and synchronization
requirements where they matter. Keep simple contracts to a single brief sentence;
explain partial outputs, retries and side effects for protocol/stateful helpers.
Document file and type responsibilities as well. Avoid repeating declaration
syntax or duplicating a header contract in its implementation. Deleted operations
need no separate comments; document ownership restrictions on the containing type.

Generate the combined native API reference from the repository root:

```sh
mkdir -p build/native-docs
doxygen config/Doxyfile
```

Open `build/native-docs/html/index.html`. The configuration includes only
first-party native code, includes static and anonymous-namespace helpers and
validates documentation syntax. The existing `app/firewall/Doxyfile` remains
available for firewall-only documentation.

Check documentation coverage separately:

```sh
python3 scripts/check_native_docs.py
```

This uses Doxygen XML with all/private extraction enabled to find undocumented
files, types and callable functions across the backend, firewall, notifications
and shared code. Public contracts can live in headers; inherited contracts count
for overrides. Deleted operations, tests and third-party code are excluded.
Macros, data members and local classes inside function bodies are not coverage
requirements. The check detects missing comments, not inaccurate contracts;
review the wording against the implementation whenever behavior changes.

## Verification

Build the affected native modules and their existing regression executables:

```sh
make -C app/firewall debug test-build lifetime-test-build
make -C app/client/backend debug regression-build lifecycle-test-build
make -C app/notifications debug test-build
python3 app/client/backend/tests/run_tests.py
python3 app/client/backend/tests/run_tests.py --lifecycle-only
```

The Python runner executes the backend, firewall and live TLS suites on Windows
or Wine. The lifecycle fixture requires an isolated Wine prefix. Its runner copies only the executables into a fresh temporary directory so an earlier test’s saved preferences cannot affect startup. Run
`app/notifications/build/tests.exe` separately on Windows or with Wine; native Windows
is needed to verify actual toast delivery and driver-backed packet interception.

### Firewall address families

`IpAddress` stores a family tag and network-order address bytes. IPv4 keys use four bytes with a zero-filled tail. Rule matching, cached DNS associations, outstanding DNS transactions, application grants and TCP streams compare the complete key. The flow table also checks both ports and the interface. Each A or AAAA record must match the question type and the terminal owner of its CNAME chain. The shortest TTL in the chain limits the grant.

The IPv6 blanket block takes precedence over all grants. A preference transition invalidates the flow epoch and enabling IPv6 filtering warms the exact-name cache. In whitelist mode the worker accepts directly carried TCP, UDP and ICMPv6 for policy checks. It limits automatic link traffic to [host neighbor discovery](https://www.rfc-editor.org/rfc/rfc4861.html#section-7) and [multicast DHCPv6 client requests](https://www.rfc-editor.org/rfc/rfc8415.html#section-7). For local TCP pairs on `127.0.0.1` or `::1`, `NetworkLocalSocketPair` requires the two sockets to have one process owner in the corresponding Windows table. During handshakes the listener must be unique and loopback-specific. The managed proxy and management service exceptions remain IPv4-only.

### Firewall website identity

The parser in `app/firewall/src/web_identity.c` accepts up to 16 KiB of ordered TCP stream data. Its caller supplies the bytes from the start of the handshake or HTTP request on every call. `WEB_IDENTITY_MORE` means the caller should retain the prefix and wait. `WEB_IDENTITY_FOUND` supplies a clear hostname for the normal policy check. `WEB_IDENTITY_OUTER_NAME` supplies a public TLS name for a separate, stricter check.

For TLS, the parser reassembles ClientHello bytes across records and reads the entire extensions vector before returning the clear SNI. A missing SNI leaves the identity unknown. The parser marks a visible SNI accompanied by a well-framed ECH offer as `WEB_IDENTITY_OUTER_NAME`. An outer name requires a literal or suffix wildcard rule, matching port and an unexpired DNS binding for that exact hostname unless strict ECH rejection is enabled, in which case every offer is denied. The parser cannot distinguish GREASE from a genuine encrypted inner name. SNI describes the initial connection. An encrypted request for another origin on the same connection is outside its visibility. [TLS handshake](https://www.rfc-editor.org/rfc/rfc8446#section-4.1.2) · [Server name indication](https://www.rfc-editor.org/rfc/rfc6066#section-3) · [TLS extension registry](https://www.iana.org/assignments/tls-extensiontype-values/tls-extensiontype-values.xhtml)

For HTTP/1, the parser recognizes individual origin-form GET and HEAD requests with one Host header. An explicit Host port must match the TCP destination. Body framing, protocol upgrades, extra bytes after the headers and other request methods have no hostname grant. Each subsequent cleartext request needs another decision. QUIC uses UDP and has no input path in this parser. [HTTP/1.1 request syntax](https://www.rfc-editor.org/rfc/rfc9112#section-3)

In direct mode, `WhitelistAllowsResolution` merges priority-sorted hostname rules, tracking excluded port ranges in a bitmap. DNS is permitted if a matching grant has an available port. The packet worker keeps separate UDP and TCP transaction tables with ten-second deadlines and checks the current rules again on the reply. Direct DNS uses the configured IPv4 and IPv6 resolvers on the selected interface. Each TCP direction has bounded in-order buffering in `WebFlowDns`, shared with the web parser through `accept_flow`. The limit is 16 KiB including length prefixes, with at most 32 held packets per direction. Oversized, incomplete at close, malformed or uncorrelated messages receive no grant. A policy epoch change invalidates pending DNS state.

The opt-in `application_tcp` section pins protected executable files at startup. `NetworkTcpOwner` or `NetworkTcpOwner6` matches the socket tuple and `ApplicationTcpAllowed` holds a live process handle for up to 30 seconds before revalidation. The executable digest is computed at load time. A new outbound SYN evicts the cached owner. The exception covers the entire endpoint for the specified executable, subject to known matching exclusions.

The firewall test-build target produces `web_identity_test.exe`. The backend regression runner includes it alongside the other firewall tests.
