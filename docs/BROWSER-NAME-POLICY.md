# Managed browser settings for direct filtering

Administrators may use [Set-BrowserNamePolicy.ps1](../scripts/Set-BrowserNamePolicy.ps1) on Windows clients with [direct hostname inspection](CLIENT-BACKEND.md#direct-web-hostname-inspection). It sets mandatory machine policies for the selected browsers. Users can continue to run those browsers under standard accounts. The script does not install a certificate, extension or proxy.

**Privacy and scope.** Disabling Encrypted Client Hello (ECH) exposes the TLS server name to network observers. Disabling browser DNS over HTTPS (DoH) can expose queries to the local network. HTTPS application data remains encrypted. The settings affect every user of the machine and persist when the firewall is paused, the client goes offline or the software is uninstalled. Use this tool on managed machines where that trade-off is appropriate. Run `Disable` to withdraw the local policy.

## Apply and inspect

Use Windows PowerShell 5.1 or newer on the client. Run changes in an elevated session. Keep a copy of the script available for removal.

```powershell
$tool = '.\scripts\Set-BrowserNamePolicy.ps1'
& $tool -Action Status
& $tool -Action Enable -Browsers Chrome,Edge,Firefox -WhatIf
& $tool -Action Enable -Browsers Chrome,Edge,Firefox -UseSystemDns
& $tool -Action Status
```

Without `-UseSystemDns`, enabling only sets the ECH policies. The switch also turns off each selected browser's built-in DoH. It leaves Windows DNS settings and other applications unchanged. Repeating `Enable` without the switch leaves previously applied DoH policies in place. To change from both controls to ECH alone, disable the selected policies and enable again without the switch.

| Browser | ECH policy | Additional policy with `-UseSystemDns` | Check after restarting |
| --- | --- | --- | --- |
| Chrome | [EncryptedClientHelloEnabled](https://chromeenterprise.google/intl/en_ca/policies/encrypted-client-hello-enabled/) = 0 | [DnsOverHttpsMode](https://chromeenterprise.google/intl/en_ca/policies/dns-over-https-mode/) = off | `chrome://policy` |
| Edge | [EncryptedClientHelloEnabled](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-policies/encryptedclienthelloenabled) = 0 | [DnsOverHttpsMode](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-policies/dnsoverhttpsmode) = off | `edge://policy` |
| Firefox | [DisableEncryptedClientHello](https://mozilla.github.io/policy-templates/#disableencryptedclienthello) = 1 | [DNSOverHTTPS](https://mozilla.github.io/enterprise-admin-reference/reference/policies/dnsoverhttps/) Enabled = 0, Locked = 1 | `about:policies` |
| Yandex Browser for organizations | No verified ECH policy | [DnsOverHttpsMode](https://browser.yandex.ru/support/browser-corporate/ru/policy/dns-over-https-mode) = off | [`browser://policy`](https://browser.yandex.ru/support/browser-corporate/ru/deployment/windows/setting-policy) |

Chrome, Edge and Firefox are selected by default for `Enable`. For Yandex Browser for organizations use `& $tool -Action Enable -Browsers Yandex -UseSystemDns` explicitly. Verify the edition and active policy before relying on that setting. Support in the consumer edition is unconfirmed. Opera is outside this tool's scope because the corresponding Windows policies could not be verified.

Restart all selected browsers, including background processes. Check the browser's effective policies and any errors. `Status` reports local 64-bit HKLM registry values. `Matches` compares the registry type and value with the requested setting. `Owned` marks values created by the script. Neither indicates whether the installed browser version honors those values. Central policies or other configuration sources can affect the result. Use the organization's existing management system where it already controls those settings.

A browser may still send a dummy ECH extension (GREASE) with ECH disabled. Firefox explicitly documents this behavior. `reject_ech=1` can therefore block ordinary HTTPS even on a managed machine. To verify actual ECH suppression, compare server-confirmed ECH negotiation before and after enabling the policy against a private ECH-capable origin. The extension alone cannot prove acceptance. These settings cannot enforce individual requests on a reused encrypted connection.

The [Windows 10 qualification](qualification/direct-web-firewall.md) used a private ECH-capable origin with the same disposable browser configuration in both phases. Chrome, Edge and Firefox negotiated genuine ECH before management and continued to load the page without ECH after management. Firefox retained its dummy extension.

## Remove

```powershell
& $tool -Action Disable -Browsers Firefox
& $tool -Action Disable
& $tool -Action Status
```

With no browser selection, `Disable` and `Status` include all supported browsers. Restart the browsers and check their policy pages again.

The script checks the requested values before applying changes. A conflict stops the operation. Existing matching settings remain unowned. On an application error, the script attempts to roll back values added in that invocation. On removal, it only deletes owned settings whose type and value still match. Changed settings are preserved. If interrupted, run `Status` and then `Disable` for the affected browsers. The ownership records are under `HKLM\SOFTWARE\BigBrother\BrowserNamePolicy`. Avoid concurrent changes from other policy managers. An identical value written later by another administrator cannot be distinguished from the script's original value.

Run `scripts/tests/Test-BrowserNamePolicy.ps1` to exercise policy selection, conflicts, idempotence, rollback and preservation of external changes. It uses an in-memory registry and, on Windows, a unique temporary key under HKCU. It does not alter live browser settings.
