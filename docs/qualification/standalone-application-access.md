# Per-application access to a shared endpoint on Windows 10

On 11 December 2026, two independent runs on Windows 10 Pro build 19045 gave the approved application access to the private test endpoint. Windows denied the same connection from a byte-identical executable at a different path. This tests the standalone-application part of the [shared-IP qualification goal](../TODO.md).

## Setup

Each run created a temporary standard user and placed two copies of a TCP client under an administrator-owned Program Files directory. The Users group had read and execute access. Each client verified its non-administrator token, opened a fresh connection to the same host and port, sent its test label and waited for the host's receipt. Both copies had SHA-256 `b50f587fba0d04528080f29a8c6d8c507466dd279aa298b5bf4de3201db5f5b1`.

An administrator installed two temporary filters in one Windows Filtering Platform dynamic session. Both matched the fixture user's SID, the private host's IPv4 address and TCP port 28691 at `ALE_AUTH_CONNECT_V4`. In the same sublayer, the higher-weight permit also matched the approved executable's `ALE_APP_ID`. A lower-weight block covered the other applications in scope. Windows derived that ID from the protected executable path. The file hash established that the programs were identical. The policy used the path for its decision. [Microsoft's filter arbitration documentation](https://learn.microsoft.com/en-us/windows/win32/fwp/filter-arbitration)

## Results

| Fresh connection | Approved executable | Control executable | Host receipts per run |
| --- | --- | --- | --- |
| Before installing the filters | OK | OK | Both labels |
| While the policy was active | OK | `WSAEACCES` (10013) | Approved label only |
| After closing the session | OK | OK | Both labels |

The host recorded the same five receipts in each run. After each session closed, WFP returned `FWP_E_FILTER_NOT_FOUND` for both filter IDs and `FWP_E_SUBLAYER_NOT_FOUND` for the sublayer. Each run removed its temporary account and program directory.

An earlier endpoint-wide test omitted the user condition. The approved connection timed out, and WFP recorded drops attributed to System against the fixture's block filter. Restricting the two rules to the test user's SID preserved access for the approved client. A production machine-wide policy also needs explicit coverage of service-owned and system-classified flows.

This qualification establishes per-executable access to one TCP endpoint on a machine running BigBrother. It used temporary WFP rules independent of BigBrother's policy delivery. Granting an app this endpoint does not distinguish the hostnames that the app can reach there. Production implementation would also need to protect the authorized executable and its directory against replacement.
