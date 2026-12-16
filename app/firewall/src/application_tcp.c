/** @file application_tcp.c
 * @brief Local executable-specific exceptions for direct TCP filtering.
 */
#include "../include/application_tcp.h"
#include "../include/network_policy.h"
#include "log/log.h"
#include <wincrypt.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define MAX_APPLICATION_RULES 32
#define APPLICATION_SLOTS 256

/** @brief Host-order IPv4 or a complete network-order IPv6 address. */
typedef struct {
    bool ipv6;
    /** @brief The ipv6 flag selects v6 when set and v4 otherwise. */
    union {
        uint32_t v4;
        IN6_ADDR v6;
    };
} ApplicationAddress;

/** @brief Keep the verified file open without write sharing. An update can replace it by rename. */
typedef struct {
    ApplicationAddress ip;
    uint16_t port;
    wchar_t image[MAX_PATH];
    HANDLE file;
    BY_HANDLE_FILE_INFORMATION info;
} ApplicationRule;

/** @brief A live process handle pins a verified owner for one short-lived TCP tuple. */
typedef struct {
    ApplicationAddress src, dst;
    uint16_t sport, dport;
    ULONGLONG until;
    HANDLE process;
} ApplicationFlow;

/** @brief Packet-thread state allocated only when a local application rule is configured. */
struct ApplicationTcp {
    size_t count;
    ApplicationRule rules[MAX_APPLICATION_RULES];
    ApplicationFlow flows[APPLICATION_SLOTS];
};

/** @brief Compute the digest at startup, outside the per-packet path. */
static bool digest_matches(HANDLE file, const wchar_t* expected) {
    BYTE digest[32], block[32768];
    DWORD size = sizeof(digest), read;
    HCRYPTPROV provider = 0;
    HCRYPTHASH hash = 0;
    bool ok = false;
    if (wcslen(expected) != 64 ||
        !CryptAcquireContextW(&provider, NULL, NULL, PROV_RSA_AES, CRYPT_VERIFYCONTEXT)) {
        return false;
    }
    if (CryptCreateHash(provider, CALG_SHA_256, 0, 0, &hash)) {
        while (ReadFile(file, block, sizeof(block), &read, NULL)) {
            if (!read) {
                if (CryptGetHashParam(hash, HP_HASHVAL, digest, &size, 0) && size == sizeof(digest)) {
                    const wchar_t* hex = L"0123456789ABCDEF";
                    wchar_t text[65] = {0};
                    for (size_t i = 0; i < sizeof(digest); ++i) {
                        text[2 * i] = hex[digest[i] >> 4];
                        text[2 * i + 1] = hex[digest[i] & 15];
                    }
                    ok = !_wcsicmp(text, expected);
                }
                break;
            }
            if (!CryptHashData(hash, block, read, 0)) {
                break;
            }
        }
        CryptDestroyHash(hash);
    }
    CryptReleaseContext(provider, 0);
    return ok;
}

/** @brief Limit trusted paths to local Program Files trees in the service's environment. */
static bool under_program_files(const wchar_t* path, const wchar_t* variable) {
    wchar_t root[MAX_PATH];
    DWORD n = GetEnvironmentVariableW(variable, root, MAX_PATH);
    return n >= 3 && n < MAX_PATH && root[1] == L':' && root[2] == L'\\' && !_wcsnicmp(root, path, n) &&
           path[n] == L'\\';
}

/** @brief Parse one exact endpoint and require the configured path to be its resolved DOS path. */
static bool load_rule(ApplicationRule* rule, wchar_t* entry) {
    wchar_t* ip = wcschr(entry, L'=');
    if (!ip || ip == entry) {
        return false;
    }
    ++ip;
    wchar_t* port;
    if (*ip == L'[') {
        port = wcschr(++ip, L']');
        if (!port || port[1] != L':') {
            return false;
        }
        *port = 0;
        port += 2;
        if (wcschr(ip, L'%') || InetPtonW(AF_INET6, ip, &rule->ip.v6) != 1) {
            return false;
        }
        // Only global and unique-local unicast addresses have unambiguous scope here.
        BYTE first = rule->ip.v6.s6_addr[0];
        if ((first & 0xe0) != 0x20 && (first & 0xfe) != 0xfc) {
            return false;
        }
        rule->ip.ipv6 = true;
    } else {
        port = wcschr(ip, L':');
        if (!port) {
            return false;
        }
        *port++ = 0;
        IN_ADDR address;
        if (InetPtonW(AF_INET, ip, &address) != 1) {
            return false;
        }
        rule->ip.v4 = ntohl(address.s_addr);
        unsigned first = rule->ip.v4 >> 24;
        if (!first || first == 127 || first >= 224) {
            return false;
        }
    }
    unsigned number = 0;
    while (*port >= L'0' && *port <= L'9') {
        number = number * 10 + (*port++ - L'0');
        if (number > 65535) {
            return false;
        }
    }
    if (!number || number == 53 || *port != L'|') {
        return false;
    }
    rule->port = (uint16_t)number;
    wchar_t* path = port + 1;
    wchar_t* hash = wcschr(path, L'|');
    if (!hash) {
        return false;
    }
    *hash++ = 0;
    size_t n = wcslen(path);
    if (n < 5 || n >= MAX_PATH || _wcsicmp(path + n - 4, L".exe") || wcschr(path + 2, L':') ||
        wcschr(path, L'/') || wcsstr(path, L"\\..\\") ||
        (!under_program_files(path, L"ProgramFiles") && !under_program_files(path, L"ProgramFiles(x86)"))) {
        return false;
    }

    HANDLE file =
        CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        return false;
    }
    wchar_t resolved[MAX_PATH + 4];
    DWORD length = GetFinalPathNameByHandleW(file, resolved, MAX_PATH + 4, FILE_NAME_NORMALIZED);
    if (length != n + 4 || wcsncmp(resolved, L"\\\\?\\", 4) || _wcsicmp(resolved + 4, path) ||
        !GetFileInformationByHandle(file, &rule->info) || !digest_matches(file, hash)) {
        CloseHandle(file);
        return false;
    }
    wcscpy(rule->image, path);
    rule->file = file;
    return true;
}

ApplicationTcp* ApplicationTcpLoad(const char* config_path) {
    wchar_t path[MAX_PATH], section[16384];
    if (!MultiByteToWideChar(CP_ACP, 0, config_path, -1, path, MAX_PATH)) {
        return NULL;
    }
    DWORD length = GetPrivateProfileSectionW(L"application_tcp", section, _countof(section), path);
    if (!length) {
        return NULL;
    }
    ApplicationTcp* policy = calloc(1, sizeof(*policy));
    if (!policy) {
        return NULL;
    }
    for (wchar_t* entry = section; *entry;) {
        wchar_t* next = entry + wcslen(entry) + 1;
        if (length >= _countof(section) - 2 || policy->count == MAX_APPLICATION_RULES ||
            !load_rule(&policy->rules[policy->count], entry)) {
            LOGE("Disabled application TCP exceptions: invalid or unverified rule %u",
                 (unsigned)policy->count + 1);
            ApplicationTcpClose(policy);
            return NULL;
        }
        policy->count++;
        entry = next;
    }
    return policy;
}

void ApplicationTcpForget(ApplicationTcp* policy, uint16_t sport) {
    ApplicationFlow* flow = &policy->flows[sport % APPLICATION_SLOTS];
    if (flow->process) {
        CloseHandle(flow->process);
        flow->process = NULL;
    }
}

void ApplicationTcpClose(ApplicationTcp* policy) {
    if (!policy) {
        return;
    }
    for (size_t i = 0; i < policy->count; ++i) {
        CloseHandle(policy->rules[i].file);
    }
    for (unsigned i = 0; i < APPLICATION_SLOTS; ++i) {
        ApplicationTcpForget(policy, i);
    }
    free(policy);
}

/** @brief Verify the current path still identifies the file pinned when the policy was loaded. */
static bool same_image(const ApplicationRule* rule, const wchar_t* image, FILETIME created) {
    if (_wcsicmp(rule->image, image) || CompareFileTime(&created, &rule->info.ftLastWriteTime) < 0) {
        return false;
    }
    HANDLE file = CreateFileW(image, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL,
                              OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        return false;
    }
    BY_HANDLE_FILE_INFORMATION info;
    bool same = GetFileInformationByHandle(file, &info) &&
                info.dwVolumeSerialNumber == rule->info.dwVolumeSerialNumber &&
                info.nFileIndexHigh == rule->info.nFileIndexHigh &&
                info.nFileIndexLow == rule->info.nFileIndexLow;
    CloseHandle(file);
    return same;
}

/** @brief Compare addresses only within the same IP family. */
static bool same_address(const ApplicationAddress* a, const ApplicationAddress* b) {
    return a->ipv6 == b->ipv6 && (a->ipv6 ? !memcmp(&a->v6, &b->v6, sizeof(a->v6)) : a->v4 == b->v4);
}

/** @brief Query the current socket owner in the appropriate address family. */
static DWORD socket_owner(const ApplicationAddress* src, const ApplicationAddress* dst, uint16_t sport,
                          uint16_t dport) {
    return src->ipv6 ? NetworkTcpOwner6(&src->v6, &dst->v6, sport, dport)
                     : NetworkTcpOwner(src->v4, dst->v4, sport, dport);
}

/** @brief Require a matching endpoint, live socket owner and pinned executable for either protocol family. */
static bool allowed(ApplicationTcp* policy, ApplicationAddress src, ApplicationAddress dst, uint16_t sport,
                    uint16_t dport) {
    ApplicationFlow* flow = &policy->flows[sport % APPLICATION_SLOTS];
    ULONGLONG now = GetTickCount64();
    if (flow->process && flow->sport == sport && flow->dport == dport && same_address(&flow->src, &src) &&
        same_address(&flow->dst, &dst) && flow->until > now &&
        WaitForSingleObject(flow->process, 0) == WAIT_TIMEOUT) {
        return true;
    }
    size_t i = 0;
    while (i < policy->count &&
           (policy->rules[i].port != dport || !same_address(&policy->rules[i].ip, &dst))) {
        ++i;
    }
    if (i == policy->count) {
        return false;
    }
    ApplicationTcpForget(policy, sport);
    DWORD pid = socket_owner(&src, &dst, sport, dport);
    if (!pid) {
        return false;
    }
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, pid);
    if (!process) {
        return false;
    }
    wchar_t image[MAX_PATH];
    DWORD length = MAX_PATH;
    FILETIME created, exited, kernel, user;
    if (QueryFullProcessImageNameW(process, 0, image, &length) &&
        GetProcessTimes(process, &created, &exited, &kernel, &user)) {
        for (; i < policy->count; ++i) {
            const ApplicationRule* rule = &policy->rules[i];
            if (rule->port == dport && same_address(&rule->ip, &dst) && same_image(rule, image, created) &&
                socket_owner(&src, &dst, sport, dport) == pid &&
                WaitForSingleObject(process, 0) == WAIT_TIMEOUT) {
                *flow = (ApplicationFlow){src, dst, sport, dport, now + 30000, process};
                return true;
            }
        }
    }
    CloseHandle(process);
    return false;
}

bool ApplicationTcpAllowed(ApplicationTcp* policy, uint32_t src, uint32_t dst, uint16_t sport,
                           uint16_t dport) {
    return allowed(policy, (ApplicationAddress){.v4 = src}, (ApplicationAddress){.v4 = dst}, sport, dport);
}

bool ApplicationTcpAllowed6(ApplicationTcp* policy, const void* src, const void* dst, uint16_t sport,
                            uint16_t dport) {
    ApplicationAddress local = {.ipv6 = true}, remote = {.ipv6 = true};
    memcpy(&local.v6, src, sizeof(local.v6));
    memcpy(&remote.v6, dst, sizeof(remote.v6));
    if (IN6_IS_ADDR_LINKLOCAL(&local.v6)) {
        return false;
    }
    return allowed(policy, local, remote, sport, dport);
}
