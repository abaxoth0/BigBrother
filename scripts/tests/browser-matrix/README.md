# Direct Windows browser qualification

Run a controlled baseline and a filtered pass on a Windows 10 guest. Edge, Chrome, Firefox, Opera and Yandex navigate directly to two names on one private IPv4 or IPv6 address. A separate origin counts requests to each hostname and records the TLS handshake name, ECH extension presence, HTTP version and connection ID. No browser extension, HTTPS proxy or Windows root-store installation is required.

## Prepare the private origin and shared folder

On a Linux host with Python 3.9+, Go 1.27.4, OpenSSL and NSS certutil, supply a Windows x64 Node executable, an unpacked playwright-core package and the official Windows geckodriver executable. The Windows 10 run used Playwright Core 1.66 and geckodriver 0.37.1. Use empty stage and private directories. Keep the private directory outside the guest share.

```sh
python3 scripts/tests/browser-matrix/prepare.py \
  --stage /path/to/guest-share/matrix --private /private/test-origin \
  --host 192.168.122.1 --guest 192.168.122.175 \
  --node /path/to/node.exe --playwright /path/to/playwright-core \
  --geckodriver /path/to/geckodriver.exe
cd /private/test-origin
BB_MATRIX_HOST=192.168.122.1 BB_MATRIX_GUEST=192.168.122.175 ./origin > events.jsonl
```

The origin needs permission to bind TCP 80/443 and UDP 443 on the specified private address. HTTP handlers accept only the fixture names from the guest, host and loopback. Keep the generated test keys on the host. Chromium-based browsers pin the fixture public key for the disposable browser process. Yandex additionally uses a fresh profile containing just the fixture leaf in its certificate database. Firefox trusts the test CA only in the disposable profile’s NSS database.

## Exercise active DNS and connection reuse

To test DNS filtering, skip the hosts-file steps below. On a private host with a spare IPv4 address reachable from the guest, start the origin with an extra resolver listener. Use the host’s actual private addresses. The example uses a separate resolver address because the virtualization service already occupies port 53 on the origin address.

```sh
BB_MATRIX_HOST=192.168.122.1 BB_MATRIX_GUEST=192.168.122.175 BB_MATRIX_DNS=172.17.0.1 ./origin > dns-events.jsonl
```

The resolver only serves the guest and never forwards queries. Set `$stage` to the shared folder in an elevated Windows PowerShell session before running the guest commands. Both test names and `unlisted.test` receive the same A answer with a 180-second TTL. Other names receive NXDOMAIN. Temporarily point the isolated guest’s IPv4 adapter at this DNS server, save and restore its original DNS configuration and clear the guest DNS cache between phases. Check for existing fixture entries in the hosts file before testing.

Run the baseline with filtering off. Enable direct inspection with `reject_ech=0` and rules `*.bbqual.test:{80|443}` and `!deny.bbqual.test:{80|443}` for the filtered pass. Retain the rules needed to manage the guest. Run the following command in each phase with the matching phase value.

```powershell
& "$stage\run-guest.ps1" -Stage $stage -Phase baseline -Browsers edge,chrome,firefox,yandex,opera,curl -Modes https,http,clear-sni,reuse
```

Check all three names with `Resolve-DnsName -Type A -DnsOnly -Server 172.17.0.1`, once normally and once with `-TcpOnly`. All six controls should succeed. Under filtering, only the allowed name should resolve on either transport. Check the independent resolver log for excluded names in the filtered interval. An excluded UDP query should return REFUSED. An excluded TCP query may time out.

The `reuse` case opens the allowed page first, tries an image from the other hostname, then loads a same-origin image. The baseline must deliver all three resources on the same HTTP/2 connection. In the filtered pass, the excluded image must fail without a server receipt and the allowed page and image must share one connection. This verifies the fresh lookup case only.

## IPv6-only origin and DNS

Repeat the DNS procedure with a private IPv6 address on each machine. For example, prepare the fixture with `--host fd42:bb:16::10 --guest fd42:bb:16::20` and run it on the host with the following environment.

```sh
BB_MATRIX_HOST=fd42:bb:16::10 BB_MATRIX_GUEST=fd42:bb:16::20 BB_MATRIX_DNS=fd42:bb:16::10 ./origin > ipv6.jsonl
```

The IPv6 fixture returns AAAA records and empty A answers. Use an isolated guest with a route for IPv6 connectivity checks. Some browsers can suppress AAAA requests when the guest has only an on-link private prefix. Confirm that all baseline cases reach the origin before activating the firewall. Keep management access over IPv4, restore the adapter settings afterwards and use a separate log per origin process.

Run `./test-dns.tests.ps1` from this source directory in PowerShell to check the expected responses without changing network settings.

Run the staged DNS check in each phase. It compares all three names over UDP and TCP. It fails on any unexpected result, including a baseline timeout. For a filtered TCP query to an excluded or unlisted name, Windows can report either `ERROR_TIMEOUT` or `NO_PACKET`. Confirm that neither name reached the fixture in the filtered interval. The same check accepts IPv4 addresses for an A-record fixture.

```powershell
& "$stage\test-dns.ps1" -Phase baseline -Resolver fd42:bb:16::10 -Origin fd42:bb:16::10
# Activate the test policy, then clear the DNS cache before repeating.
& "$stage\test-dns.ps1" -Phase filtered -Resolver fd42:bb:16::10 -Origin fd42:bb:16::10
```

Set `block_ipv6=0` alongside `inspect_web_names=1` for the filtered phase. Supply `--origin-address fd42:bb:16::10` to the verifier to require IPv6 receipts in both phases. This option needs logs from the updated fixture.

## Hosts-file controls for exact rules

Use an elevated 64-bit PowerShell on the guest to provision and delete the standard account. Each case starts a real browser from its installed location with a fresh profile. When Opera is installed in the original user's private profile, the coordinator copies only its application directory and compares both launcher and browser executable hashes. Pass `-OperaPath` for another installation.

```powershell
$stage = 'Z:\matrix'
& "$stage\fixture-hosts.ps1" -Action Add -Address 192.168.122.1
try {
    & "$stage\run-guest.ps1" -Stage $stage -Phase baseline -Modes https,http,clear-sni
    # Enable inspect_web_names=1 with reject_ech=0 and apply exact allow.bbqual.test:80 and :443 rules.
    # Leave deny.bbqual.test outside the policy. Keep proxy mode off for these direct tests.
    & "$stage\run-guest.ps1" -Stage $stage -Phase filtered -Modes https,http,clear-sni
} finally {
    & "$stage\fixture-hosts.ps1" -Action Remove -Address 192.168.122.1
}
```

The operator controls the installed policy and restores it afterwards. The coordinator prints no success verdict. It writes one `result-*` directory per invocation, with executable versions, browser observations, standard-user exit statuses and account cleanup. Use `-Browsers firefox,opera` to run a subset, or `-Browsers curl` to test the installed Windows curl executable in separate processes for each hostname. Curl verifies the fixture CA from a file and uses Schannel best-effort revocation for the offline private issuer. Windows 10 Schannel can negotiate TLS 1.2 with this fixture.

- `https` opens HTTPS with the browser's normal TLS options. The fixture has no encrypted ClientHello DNS configuration. An ECH extension on a clear-name connection to this fixture can be GREASE.
- `http` requires origin receipts on plaintext port 80. The verifier rejects a browser upgrade to HTTPS.
- `clear-sni` disables ECH and QUIC in the disposable profile. The verifier requires origin ClientHello evidence for the absence of the ECH extension.
- `h3` is an optional baseline transport check. The verifier requires real HTTP/3 receipts. Firefox controls its own transport selection. The TCP hostname filtering test uses `https` and `clear-sni`.

For the ordinary HTTP and HTTPS cases the first navigation in a fresh connection pool targets the second hostname. Both names must load in the baseline. In the filtered phase that navigation must fail, while the allowed site and its 1×1 image must load. This ordering tests the initial connection decision. Per-request enforcement on a previously admitted HTTP/2 or HTTP/3 connection requires separate qualification.

## Isolate managed ECH negotiation

Start a second instance in the private directory. It serves the HTTPS origin on TCP 28443 and a guest-only DNS-over-HTTPS fixture on TCP 28444. It generates a temporary ECH key in memory. Each request records the TLS server’s ECH acceptance decision.

```sh
BB_MATRIX_HOST=192.168.122.1 BB_MATRIX_GUEST=192.168.122.175 BB_MATRIX_ECH=1 ./origin > ech-events.jsonl
```

Use a clean test guest without existing ECH or browser DNS policies. Keep the packet firewall inactive during this isolated policy comparison. Run both phases using the same disposable profile settings. Do not enable `-UseSystemDns` for this comparison because the test needs the private DNS-over-HTTPS resolver in both phases.

```powershell
$tool = '.\scripts\Set-BrowserNamePolicy.ps1'
$cases = @{ Stage=$stage; Browsers=@('chrome','edge','firefox'); Modes='ech-policy'; EchFixture='192.168.122.1' }
& "$stage\run-guest.ps1" @cases -Phase baseline
try {
    & $tool -Action Enable
    & "$stage\run-guest.ps1" @cases -Phase filtered
} finally {
    & $tool -Action Disable -Browsers Chrome,Edge,Firefox
}
```

Verify against `ech-events.jsonl` using the baseline and filtered directories from this comparison. The verifier requires genuine ECH before management and successful HTTPS without ECH afterwards. A dummy extension may still be present.

## Verify the origin receipts

```sh
python3 scripts/tests/browser-matrix/verify.py /share/matrix/result-FILTERED /private/test-origin/events.jsonl \
  --baseline /share/matrix/result-BASELINE --require-ech-offer
python3 -m unittest discover -s scripts/tests/browser-matrix
node --test scripts/tests/browser-matrix/browser.test.cjs
(cd scripts/tests/browser-matrix/origin && go test ./... && go vet ./...)
```

Use `--require-ech-offer` only for the ordinary GREASE regression with browser ECH policies inactive. It requires the origin to observe the ECH extension on ordinary browser HTTPS connections in both phases. The fixture has no ECH configuration, so these offers exercise GREASE. The explicit clear-SNI controls must omit the extension, and curl uses its own TLS defaults.

The verifier matches unique tokens, HTTP authority, transport and a corresponding control for each browser version and mode. It fails on an excluded origin receipt, missing allowed page/image, unconfirmed transport, missing browser or incomplete account cleanup. Use multiple `--baseline` arguments for controls split across separate invocations. A single case JSONL can also be supplied together with its original session and exit-status files. Stop the fixture, archive the logs you need and remove its disposable keys.
