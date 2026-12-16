# Direct Windows browser qualification

Run a controlled baseline and a filtered pass on a Windows 10 guest. Edge, Chrome, Firefox, Opera and Yandex navigate directly to two names on one private IPv4 address. A separate origin counts requests to each hostname and records the TLS handshake name, ECH extension presence, HTTP version and connection ID. No browser extension, HTTPS proxy or Windows root-store installation is required.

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

## Run the controls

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

The first navigation in a fresh connection pool targets the second hostname. Both names must load in the baseline. In the filtered phase that navigation must fail, while the allowed site and its 1×1 image must load. This ordering tests the initial connection decision. Per-request enforcement on a previously admitted HTTP/2 or HTTP/3 connection requires separate qualification.

## Verify the origin receipts

```sh
python3 scripts/tests/browser-matrix/verify.py /share/matrix/result-FILTERED /private/test-origin/events.jsonl \
  --baseline /share/matrix/result-BASELINE --require-ech-offer
python3 -m unittest discover -s scripts/tests/browser-matrix
node --test scripts/tests/browser-matrix/browser.test.cjs
```

Use `--require-ech-offer` for the GREASE regression. It requires the origin to observe the ECH extension on ordinary browser HTTPS connections in both phases. The fixture has no ECH configuration, so these offers exercise GREASE. The explicit clear-SNI controls must omit the extension, and curl uses its own TLS defaults.

The verifier matches unique tokens, HTTP authority, transport and a corresponding control for each browser version and mode. It fails on an excluded origin receipt, missing allowed page/image, unconfirmed transport, missing browser or incomplete account cleanup. Use multiple `--baseline` arguments for controls split across separate invocations. A single case JSONL can also be supplied together with its original session and exit-status files. Stop the fixture, archive the logs you need and remove its disposable keys.
