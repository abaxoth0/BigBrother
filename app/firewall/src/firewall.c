/** @file firewall.c
 * @brief Main firewall service implementation using WinDivert.
 */

#include <assert.h>
#include <errno.h>
#include <errhandlingapi.h>
#include <handleapi.h>
#include <libloaderapi.h>
#include <minwindef.h>
#include <stdarg.h>
#include <stdlib.h>
#include <winsock2.h>
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <windivert.h>
#include <winsvc.h>
#include <inttypes.h>
#include <ws2tcpip.h>
#include <windns.h>
#include "../include/network_policy.h"
#include "../include/application_tcp.h"
#include "../include/web_flow.h"
#include "../include/common.h"
#include "../include/firewall.h"
#include "../include/dns.h"
#include "../include/ipc.h"
#include "log/log.h"
#include "version.h"
#include "backend_lifetime.h"

SERVICE_STATUS g_ServiceStatus = {0};
SERVICE_STATUS_HANDLE g_StatusHandle = NULL;
HANDLE g_ServiceStopEvent = NULL;
static SRWLOCK service_status_lock = SRWLOCK_INIT;
static HANDLE resolve_policy_event;

Whitelist g_Whitelist = {0};
// Exception (!domain) rules. Checked separately from g_Whitelist so allow-rule
// matching never iterates over exception entries.
Whitelist g_Blacklist = {0};
IpAllowlist g_IpAllowlist = {0};
// IPs resolved for domains that match an exception (!domain) rule. Checked
// BEFORE the allowlist so an excepted domain stays blocked even when it shares
// a CDN IP with an allowed domain.
IpAllowlist g_IpBlocklist = {0};
SRWLOCK g_AllowlistLock = SRWLOCK_INIT;
volatile int g_FiltrationEnabled = 1;
volatile LONG g_BlockIpv6 = 1;
volatile LONG g_FilterEpoch = 0;

StringView g_FilterExpr = {0};

#define STATUS_OK 0
#define STATUS_INITIALIZATION_FAILED 10
#define STATUS_FAILED_TO_READ_WHITELIST 11
#define STATUS_FAILED_TO_START_SERVICE 12

#define STATUS_UNSPECIFIED_ERROR -1

// Blocklist entries are kept far longer than the DNS TTL: an excepted domain
// must stay blocked even if its IP is shared with an allowed domain and only
// the allowed domain keeps resolving. Cleared on whitelist reload/set.
#define IP_BLOCKLIST_TTL (7 * 24 * 3600)

// TODO: Allow user to specify whitelist path
static char g_WhitelistPath[MAX_PATH] = "whitelist.txt";
static char g_ConfigPath[MAX_PATH] = "config\\config.ini";
static char g_InstallPath[MAX_PATH] = {0};
/**
 * @brief Write the executable directory with its trailing backslash.
 * @pre buf has room for the full module path and terminating NUL.
 */
static void get_exe_path(char* buf, size_t size) {
    char* name = buf + GetModuleFileName(NULL, buf, (DWORD)size);
    // Find last backslash
    while (name > buf && *(name - 1) != '\\') name--;
    *name = '\0';
}

/** @brief Initialize installation-relative whitelist/config paths before service workers start. */
static void init_paths(void) {
    get_exe_path(g_InstallPath, sizeof(g_InstallPath));
    snprintf(g_WhitelistPath, sizeof(g_WhitelistPath), "%s\\whitelist.txt", g_InstallPath);
    snprintf(g_ConfigPath, sizeof(g_ConfigPath), "%s\\config\\config.ini", g_InstallPath);
}

/**
 * @brief Rotate the session log and configure the existing logger's path and rotation limits.
 * @pre Installation paths are initialized; called during startup before packet logging.
 * Falls back to a temporary log path if the installation log cannot be opened.
 */
static void init_logging(void) {
    char logs_dir[LOG_PATH_MAX];
    snprintf(logs_dir, sizeof(logs_dir), "%s\\logs", g_InstallPath);
    CreateDirectory(logs_dir, NULL);

    char log_path[LOG_PATH_MAX];
    snprintf(log_path, sizeof(log_path), "%s\\firewall.binlog", logs_dir);

    // Rotate any pre-existing log before the logger starts, so this session
    // always writes to a fresh file (avoids replaying old entries on the client).
    log_rotate_file(log_path);

    // Set log path in global context
    extern LoggerContext* g_logger;
    if (g_logger) {
        snprintf(g_logger->log_path, sizeof(g_logger->log_path), "%s", log_path);
        g_logger->max_file_size = LOG_MAX_FILE_SIZE;
        g_logger->max_files = LOG_MAX_FILES;
    }
    
    FILE* f = fopen(log_path, "a");
    if (!f) {
        char temp_path[LOG_PATH_MAX];
        GetTempPath(sizeof(temp_path), temp_path);
        snprintf(log_path, sizeof(log_path), "%sBigBrother_firewall.binlog", temp_path);
        if (g_logger) {
            snprintf(g_logger->log_path, sizeof(g_logger->log_path), "%s", log_path);
        }
        f = fopen(log_path, "a");
    }
    
    // Legacy - still needed for sync writes if needed
    if (f) {
        LogFile = f;
    }
}



/** @brief Import matching Windows resolver answers under the currently active rule set. */
static size_t warm_cached_domain(char *domain, PDNS_RECORD records, WORD type) {
    char *terminal = domain;
    uint32_t ttl = UINT32_MAX;
    for (unsigned depth = 0;; ++depth) {
        const DNS_RECORD *alias = NULL;
        for (const DNS_RECORD *r = records; r; r = r->pNext) {
            if (r->Flags.S.Section != DnsSectionAnswer || r->wType != DNS_TYPE_CNAME ||
                !r->pName || !DnsNameCompare_A(terminal, r->pName)) continue;
            if (alias || !r->Data.CNAME.pNameHost) return 0;
            alias = r;
        }
        if (!alias) break;
        if (depth >= DNS_MAX_IPS) return 0;
        if (ttl > alias->dwTtl) ttl = alias->dwTtl;
        terminal = alias->Data.CNAME.pNameHost;
    }
    AcquireSRWLockExclusive(&g_AllowlistLock);
    bool allow = WhitelistMatches(&g_Whitelist, domain, RULE_ANY_PORT);
    bool deny = WhitelistMatches(&g_Blacklist, domain, RULE_ANY_PORT);
    size_t count = 0;
    for (const DNS_RECORD *r = records; r && (allow || deny); r = r->pNext) {
        if (r->Flags.S.Section != DnsSectionAnswer || r->wType != type ||
            !r->pName || !DnsNameCompare_A(terminal, r->pName)) continue;
        IpAddress ip = type == DNS_TYPE_A ? Ip4(ntohl(r->Data.A.IpAddress)) : Ip6(&r->Data.AAAA.Ip6Address);
        if (allow) IpAllowlistAdd(&g_IpAllowlist, ip, domain, ttl < r->dwTtl ? ttl : r->dwTtl);
        if (deny) IpAllowlistAdd(&g_IpBlocklist, ip, domain, IP_BLOCKLIST_TTL);
        ++count;
    }
    ReleaseSRWLockExclusive(&g_AllowlistLock);
    return count;
}

/** @brief Snapshot exact rules and consult the Windows resolver without holding the packet lock. */
static bool resolve_policy(bool cache_only) {
    if (!g_FiltrationEnabled) return false;
    bool missed = false;
    AcquireSRWLockShared(&g_AllowlistLock);
    size_t capacity = g_Whitelist.count + g_Blacklist.count, count = 0;
    char (*domains)[MAX_DOMAIN_LEN] = calloc(capacity, sizeof(*domains));
    if (domains) {
        for (int i = 0; i < 2; ++i) {
            const Whitelist *list = i ? &g_Whitelist : &g_Blacklist;
            for (size_t j = 0; j < list->count; ++j) {
                const WhitelistEntry *rule = &list->entries[j];
                if (!rule->is_ip && rule->domain[0] != '*' && rule->domain[0] != '"')
                    strcpy(domains[count++], rule->pattern_lower);
            }
        }
    }
    ReleaseSRWLockShared(&g_AllowlistLock);

    DWORD options = DNS_QUERY_TREAT_AS_FQDN | DNS_QUERY_NO_MULTICAST | DNS_QUERY_NO_NETBT;
    if (cache_only) options |= DNS_QUERY_NO_WIRE_QUERY;
    const WORD types[] = {DNS_TYPE_A, DNS_TYPE_AAAA};
    for (size_t family = 0; family < 2; ++family) {
        WORD type = types[family];
        for (size_t i = 0; i < count; ++i) {
            if ((family && InterlockedCompareExchange(&g_BlockIpv6, 0, 0)) ||
                WaitForSingleObject(g_ServiceStopEvent, 0) == WAIT_OBJECT_0 ||
                (!cache_only && WaitForSingleObject(resolve_policy_event, 0) == WAIT_OBJECT_0)) break;
            PDNS_RECORD records = NULL;
            DNS_STATUS status = DnsQuery_A(domains[i], type, options, NULL, &records, NULL);
            size_t learned = status == ERROR_SUCCESS ? warm_cached_domain(domains[i], records, type) : 0;
            missed |= !learned;
            LOGF("[Firewall] DNS %s %s %s: %zu address(es), status %ld", cache_only ? "cache" : "lookup",
                 family ? "AAAA" : "A", domains[i], learned, (long)status);
            if (records) DnsRecordListFree(records, DnsFreeRecordList);
        }
    }
    free(domains);
    return missed;
}

void PreResolveWhitelist(void) {
    if (resolve_policy(true) && resolve_policy_event) SetEvent(resolve_policy_event);
}

/**
 * @brief Load the whitelist from the specified file path.
 *
 * @param[in] path Path to whitelist file. If NULL, uses default path.
 *
 * @return STATUS_OK on success, STATUS_FAILED_TO_READ_WHITELIST on failure.
 */
int LoadWhiteList(char* path) {
    if (!path) path = g_WhitelistPath;
    LOGF("[INFO] Reading whitelist at: %s", path);

    FILE *f = fopen(path, "rb");
    if (!f) {
        LOGE("Cannot open firewall whitelist: %s (errno %d)", path, errno);
        return STATUS_FAILED_TO_READ_WHITELIST;
    }

    if (fseek(f, 0, SEEK_END) != 0) { fclose(f); return STATUS_FAILED_TO_READ_WHITELIST; }
    long length = ftell(f);
    if (length < 0 || fseek(f, 0, SEEK_SET) != 0) { fclose(f); return STATUS_FAILED_TO_READ_WHITELIST; }
    char* data = malloc((size_t)length + 1);
    if (!data) { fclose(f); return STATUS_FAILED_TO_READ_WHITELIST; }
    size_t size = fread(data, 1, (size_t)length, f);
    int failed = ferror(f) || size != (size_t)length || memchr(data, 0, size) != NULL;
    fclose(f);
    data[size] = '\0';
    int loaded = failed ? -1 : size ? WhitelistLoadFromData(&g_Whitelist, &g_Blacklist, data, size) : 0;
    free(data);
    if (loaded != 0) return STATUS_FAILED_TO_READ_WHITELIST;
    if (!size) {
        WhitelistClear(&g_Whitelist);
        WhitelistClear(&g_Blacklist);
    }
    IpAllowlistPurgeUnowned(&g_IpAllowlist, &g_Whitelist, &g_Blacklist);
    IpAllowlistPurgeUnowned(&g_IpBlocklist, &g_Blacklist, &g_Whitelist);

    InterlockedIncrement(&g_FilterEpoch);
    LOGF("[INFO] Loaded %zu whitelisted domains, %zu exception rules, and %zu IPs",
          g_Whitelist.count, g_Blacklist.count, g_IpAllowlist.count);

    return STATUS_OK;
}

/** @brief Restore the IPv6 preference before the first DNS lookup and create only missing policy files. */
static int load_initial_policy(void) {
    char block[8];
    GetPrivateProfileStringA("filtration", "block_ipv6", "1", block, sizeof(block), g_ConfigPath);
    InterlockedExchange(&g_BlockIpv6, strcmp(block, "0") != 0);
    HANDLE file = CreateFileA(g_WhitelistPath, GENERIC_WRITE, FILE_SHARE_READ, NULL,
                              CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file != INVALID_HANDLE_VALUE) {
        CloseHandle(file);
    } else if (GetLastError() != ERROR_FILE_EXISTS && GetLastError() != ERROR_ALREADY_EXISTS) {
        // An existing read-only or locked file still needs an ordinary read attempt.
        LOGF("[Firewall] Checking existing whitelist after create returned %lu", GetLastError());
    }
    return LoadWhiteList(NULL);
}

#define PACKET_SIZE WINDIVERT_MTU_MAX

/**
 * @brief Allocate a new packet buffer.
 *
 * @return Caller-owned PACKET_SIZE buffer to free(), or NULL after logging allocation failure.
 */
char* NewPacketBuffer() {
    char* packet = malloc(PACKET_SIZE);
    if (!packet) {
        LOGE("Failed to allocate packet buffer (%u bytes)", PACKET_SIZE);
    }
    return packet;
}

/**
 * @brief Reinject a borrowed packet through WinDivert and rate-limit send-failure diagnostics.
 * @return 1 on success, 0 on failure; counts drops atomically across callers.
 */
static int SendPacket(HANDLE handle, void* data, UINT len, WINDIVERT_ADDRESS* addr) {
    static LONG drop_count = 0;
    if (!WinDivertSend(handle, data, len, NULL, addr)) {
        LONG drops = InterlockedIncrement(&drop_count);
        if (drops == 1 || drops % 1000 == 0) {
            LOGE("WinDivertSend failed (%lu), total drops: %ld", GetLastError(), drops);
        }
        return 0;
    }
    return 1;
}

// Rate-limit blocked-packet logging: remember the last time each destination IP
// was logged and skip repeats within BLOCK_LOG_INTERVAL_MS. Prevents the packet
// thread from hammering the log critical section when filtering blocks a whole
// subnet/domain at once.
#define BLOCK_LOG_INTERVAL_MS 1000
#define BLOCK_LOG_SLOTS 64

/** @brief Destination key and last emitted tick used by the packet thread's log rate limiter. */
typedef struct {
    IpAddress ip;
    DWORD last_log_ms;
} BlockLogEntry;

/**
 * @brief Rate-limit repeated blocked destinations using a bounded round-robin cache.
 * @param dest_ip Destination address used as an opaque key; callers must use consistent byte order.
 * @return 1 if this destination should be logged now, 0 within BLOCK_LOG_INTERVAL_MS of its last log.
 * @pre Called only by the packet-processing thread; the static cache is not synchronized.
 */
static int should_log_block(IpAddress dest_ip) {
    static BlockLogEntry entries[BLOCK_LOG_SLOTS];
    static size_t next = 0;
    DWORD now = GetTickCount();
    for (size_t i = 0; i < BLOCK_LOG_SLOTS; i++) {
        if (IpEqual(entries[i].ip, dest_ip)) {
            // Signed difference is wraparound-safe for GetTickCount.
            if ((int32_t)(now - entries[i].last_log_ms) < BLOCK_LOG_INTERVAL_MS) return 0;
            entries[i].last_log_ms = now;
            return 1;
        }
    }

    // Not tracked yet — evict a slot (round-robin) and log.
    entries[next].ip = dest_ip;
    entries[next].last_log_ms = now;
    next = (next + 1) % BLOCK_LOG_SLOTS;
    return 1;
}

#define DNS_PENDING_SLOTS 512

/** @brief A short-lived resolver request tracked on the packet-processing thread. */
typedef struct {
    IpAddress client, resolver;
    uint32_t iface;
    uint16_t port, id, type;
    char domain[MAX_DOMAIN_LEN];
    ULONGLONG until;
} PendingDns;

/** @brief Bind an answer to a recent allowed query on the same socket, interface and resolver. */
static bool dns_exchange(PendingDns *pending, const DnsPacket *dns, bool response, IpAddress client,
                         IpAddress resolver, uint32_t iface, uint16_t port) {
    if (!dns->is_valid || dns->question.qclass != 1) return false;
    size_t slot = (IpHash(client) ^ IpHash(resolver) ^ iface ^ port ^ dns->header.transaction_id) % DNS_PENDING_SLOTS;
    PendingDns* entry = NULL;
    ULONGLONG now = GetTickCount64();
    for (unsigned i = 0; i < 8; ++i) {
        PendingDns* candidate = &pending[(slot + i) % DNS_PENDING_SLOTS];
        if (candidate->until <= now) {
            if (!entry) {
                entry = candidate;
            }
        } else if (IpEqual(candidate->client, client) && IpEqual(candidate->resolver, resolver) &&
                   candidate->iface == iface && candidate->port == port &&
                   candidate->id == dns->header.transaction_id && candidate->type == dns->question.type &&
                   !strcmp(candidate->domain, dns->question.domain)) {
            if (response) {
                candidate->until = 0;
                return true;
            }
            entry = candidate;
            break;
        }
    }
    if (response || !entry) {
        return false;
    }
    *entry = (PendingDns){.client = client, .resolver = resolver, .iface = iface,
        .port = port, .id = dns->header.transaction_id, .type = dns->question.type, .until = now + 10000};
    strcpy(entry->domain, dns->question.domain);
    return true;
}

/** @brief Save only answer records from a matched transaction while holding the policy lock. */
static void learn_answers(const DnsPacket* dns) {
    const char* name = dns->question.domain;
    bool permit = WhitelistMatches(&g_Whitelist, name, RULE_ANY_PORT);
    bool deny = WhitelistMatches(&g_Blacklist, name, RULE_ANY_PORT);
    for (uint32_t i = 0; i < dns->answer_count; ++i) {
        const DnsAnswer* record = &dns->answers[i];
        if (permit) {
            IpAllowlistAdd(&g_IpAllowlist, record->ip, name, record->ttl);
        }
        if (deny) {
            IpAllowlistAdd(&g_IpBlocklist, record->ip, name, IP_BLOCKLIST_TTL);
        }
    }
}

/** @brief Resolver tuple in client-to-server order for both halves of a TCP exchange. */
typedef struct {
    PendingDns* pending;
    WebTuple client;
    bool response;
} DnsConnection;

/** @brief Check each length-delimited DNS message before forwarding the TCP data. */
static bool allowed_dns_frame(const uint8_t* message, size_t length, void* context) {
    DnsConnection* conn = context;
    WebTuple t = conn->client;
    DnsPacket dns = DnsParse(message, length);
    if (!dns.is_valid || dns.is_response != conn->response || dns.question.qclass != 1 ||
        (!conn->response && !DnsGetQuestionEnd(message, length)) ||
        !strcmp(dns.question.domain, "use-application-dns.net") ||
        !WhitelistAllowsResolution(&g_Whitelist, &g_Blacklist, dns.question.domain) ||
        !dns_exchange(conn->pending, &dns, conn->response, t.src, t.dst, t.iface, t.sport)) {
        return false;
    }
    if (conn->response) {
        learn_answers(&dns);
    }
    return true;
}

/** @brief Destination and lookup time for an inspected connection. */
typedef struct {
    IpAddress ip;
    int port;
    time_t now;
    bool reject_ech;
} WebDestination;

/** @brief Check the claimed name against both the current rules and the destination's unexpired DNS answers. */
static bool allowed_web_name(const char *name, bool outer_name, void *context) {
    const WebDestination *dest = context;
    if (outer_name && (dest->reject_ech || !name)) return false;
    const AllowedIp *entry = IpAllowlistLookup(&g_IpAllowlist, dest->ip, dest->now);
    for (const CachedDomain *d = entry ? entry->domains : NULL; d; d = d->next) {
        if (d->expires <= dest->now || (name && _stricmp(name, d->domain))) continue;
        if (outer_name)
            return WhitelistAllowsOuterName(&g_Whitelist, &g_Blacklist, name, dest->ip, dest->port);
        if (WhitelistAllowsRequest(&g_Whitelist, &g_Blacklist, d->domain, dest->ip, dest->port)) return true;
    }
    return false;
}

/** @brief An application exception has lower priority than any known endpoint exclusion.
 * @pre The caller holds the allowlist lock.
 */
static bool application_excluded(IpAddress ip, int port, time_t now) {
    return WhitelistAllows(&g_Blacklist, &(Whitelist){0}, &g_IpAllowlist, &g_IpBlocklist, ip, port, now);
}

/** @brief Permit host-side neighbor discovery and DHCPv6 multicast on the local link. */
static bool link_control6(const WINDIVERT_IPV6HDR* ip, const WINDIVERT_ICMPV6HDR* icmp,
                          uint16_t sport, uint16_t dport, UINT size) {
    const uint8_t* dst = (const uint8_t*)ip->DstAddr;
    static const uint8_t routers[16] = {0xff, 2, [15] = 2};
    static const uint8_t dhcp[16] = {0xff, 2, [13] = 1, [15] = 2};
    if (ip->NextHdr == IPPROTO_UDP)
        return sport == 546 && dport == 547 && size >= 4 && !memcmp(dst, dhcp, 16);
    if (ip->NextHdr != IPPROTO_ICMPV6 || !icmp || icmp->Code || ip->HopLimit != 255) return false;
    if (icmp->Type == 133) return !memcmp(dst, routers, 16);
    if ((icmp->Type != 135 && icmp->Type != 136) || size < 16) return false;
    const uint8_t* target = (const uint8_t*)(icmp + 1);
    if (target[0] == 0xff) return false;
    if (icmp->Type == 136) {
        static const uint8_t nodes[16] = {0xff, 2, [15] = 1};
        return dst[0] != 0xff || !memcmp(dst, nodes, 16);
    }
    static const uint8_t solicited[13] = {0xff, 2, [11] = 1, 0xff};
    return !memcmp(dst, target, 16) ||
           (!memcmp(dst, solicited, 13) && !memcmp(dst + 13, target + 13, 3));
}

#define WINDIVERT_FILTER "ip or ipv6"
#define PACKET_QUEUE_TIMEOUT 500 // ms

/**
 * @brief Main firewall service thread.
 *
 * Opens WinDivert handle and processes network packets,
 * filtering based on whitelist and IP allowlist.
 *
 * @param[in] lpParam Optional borrowed event signaled when packet processing is ready.
 *
 * @return Thread exit status.
 */
DWORD WINAPI FirewallServiceThread(LPVOID lpParam) {
    WINDIVERT_ADDRESS addr;
    UINT recv_len;
    char* packet = NewPacketBuffer();
    if (!packet) return ERROR_NOT_ENOUGH_MEMORY;
    HANDLE handle = WinDivertOpen(WINDIVERT_FILTER, WINDIVERT_LAYER_NETWORK, 0, 0);

    if (handle == INVALID_HANDLE_VALUE) {
        LOGE("Failed to open WinDivert handle. Error code: %lu", GetLastError());
        free(packet);
        return STATUS_UNSPECIFIED_ERROR;
    }

    if (!WinDivertSetParam(handle, WINDIVERT_PARAM_QUEUE_TIME, PACKET_QUEUE_TIMEOUT)) {
        LOGE("Failed to set packet queue timeout. Error code: %lu", GetLastError());
        WinDivertClose(handle);
        free(packet);
        return STATUS_UNSPECIFIED_ERROR;
    }

    HANDLE recv_event = CreateEvent(NULL, TRUE, FALSE, NULL);
    if (!recv_event) {
        WinDivertClose(handle);
        free(packet);
        return STATUS_UNSPECIFIED_ERROR;
    }
    HANDLE recv_waits[] = {g_ServiceStopEvent, recv_event};

    PWINDIVERT_IPHDR ip_hdr = NULL;
    PWINDIVERT_IPV6HDR ip6 = NULL;
    PWINDIVERT_ICMPV6HDR icmp6 = NULL;
    PWINDIVERT_TCPHDR tcp_hdr = NULL;
    PWINDIVERT_UDPHDR udp_hdr = NULL;

    // payload_ptr is set by WinDivertHelperParsePacket to point into the packet
    // buffer; payload_len holds the parsed payload size (DNS payloads < 512 bytes).
    void* payload_ptr = NULL;
    UINT payload_len = 0;

    // UDP and TCP use independent DNS transaction spaces.
    PendingDns* pending = calloc(2 * DNS_PENDING_SLOTS, sizeof(*pending));
    bool inspect_web = GetPrivateProfileIntA("filtration", "inspect_web_names", 0, g_ConfigPath) != 0;
    bool reject_ech = GetPrivateProfileIntA("filtration", "reject_ech", 0, g_ConfigPath) != 0;
    WebFlows *web_flows = inspect_web ? WebFlowsCreate() : NULL;
    WebFlows* dns_flows = inspect_web ? WebFlowsCreate() : NULL;
    LONG web_epoch = InterlockedCompareExchange(&g_FilterEpoch, 0, 0);
    LONG dns_epoch = web_epoch;
    if (!pending || (inspect_web && (!web_flows || !dns_flows))) {
        free(pending);
        WebFlowsDestroy(web_flows);
        WebFlowsDestroy(dns_flows);
        CloseHandle(recv_event);
        WinDivertClose(handle);
        free(packet);
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    NetworkPolicy network = {0};
    ApplicationTcp* applications = inspect_web ? ApplicationTcpLoad(g_ConfigPath) : NULL;
    if (lpParam) SetEvent((HANDLE)lpParam);
    DLOGF("Firewall started");

    // Backoff counter: if WinDivertRecv keeps failing (e.g. driver detach), avoid
    // busy-spinning at 100% CPU.
    int recv_failures = 0;

    while (WaitForSingleObject(g_ServiceStopEvent, 0) != WAIT_OBJECT_0) {
        OVERLAPPED recv_io = {0};
        recv_io.hEvent = recv_event;
        ResetEvent(recv_event);
        UINT addr_len = sizeof(addr);
        BOOL received = WinDivertRecvEx(handle, packet, PACKET_SIZE, &recv_len,
                                       0, &addr, &addr_len, &recv_io);

        if (!received && GetLastError() == ERROR_IO_PENDING) {
            DWORD wait_result = WaitForMultipleObjects(2, recv_waits, FALSE, INFINITE);
            if (wait_result != WAIT_OBJECT_0 + 1) {
                // Drain cancellation before releasing the packet and OVERLAPPED.
                CancelIoEx(handle, &recv_io);
                DWORD transferred;
                GetOverlappedResult(handle, &recv_io, &transferred, TRUE);
                break;
            }
            DWORD transferred;
            received = GetOverlappedResult(handle, &recv_io, &transferred, FALSE);
            if (received) recv_len = transferred;
        }

        if (!received) {
            recv_failures++;
            if (recv_failures > 1 && recv_failures % 100 == 1) {
                LOGE("WinDivertRecv failed %d consecutive times (last error: %lu)",
                     recv_failures, GetLastError());
            }
            if (recv_failures >= 50) {
                // Back off — something is wrong with the filter/driver.
                Sleep(50);
            }
            continue;
        }
        recv_failures = 0;

        ip_hdr = NULL;
        ip6 = NULL;
        icmp6 = NULL;
        tcp_hdr = NULL;
        udp_hdr = NULL;

        BOOL ok = WinDivertHelperParsePacket(
            packet, recv_len,
            &ip_hdr, &ip6, NULL,
            NULL, &icmp6,
            &tcp_hdr,
            &udp_hdr,
            (void*)&payload_ptr, &payload_len,
            NULL, NULL
        );

        NetworkPolicyRefresh(&network, g_ConfigPath);
        if (addr.IPv6 && (network.managed_web || InterlockedCompareExchange(&g_BlockIpv6, 0, 0))) {
            if (!g_FiltrationEnabled || !addr.Outbound) SendPacket(handle, packet, recv_len, &addr);
            continue;
        }
        if (!ok || (addr.IPv6 ? !ip6 : !ip_hdr)) {
            if (!g_FiltrationEnabled || !addr.Outbound) SendPacket(handle, packet, recv_len, &addr);
            continue;
        }
        if (inspect_web && addr.Outbound && g_FiltrationEnabled && ip_hdr &&
            (WINDIVERT_IPHDR_GET_MF(ip_hdr) || WINDIVERT_IPHDR_GET_FRAGOFF(ip_hdr))) continue;

        // Only directly carried transports are supported. Never classify a fragment as portless traffic.
        if (ip6 && !((ip6->NextHdr == IPPROTO_TCP && tcp_hdr) ||
                     (ip6->NextHdr == IPPROTO_UDP && udp_hdr) ||
                     (ip6->NextHdr == IPPROTO_ICMPV6 && icmp6))) {
            if (!g_FiltrationEnabled || !addr.Outbound) SendPacket(handle, packet, recv_len, &addr);
            continue;
        }

        uint32_t src4 = ip_hdr ? ntohl(ip_hdr->SrcAddr) : 0;
        uint32_t dst4 = ip_hdr ? ntohl(ip_hdr->DstAddr) : 0;
        IpAddress src_ip = ip6 ? Ip6(ip6->SrcAddr) : Ip4(src4);
        IpAddress dest_ip = ip6 ? Ip6(ip6->DstAddr) : Ip4(dst4);
#ifdef DEBUG
        char src[INET6_ADDRSTRLEN], dst[INET6_ADDRSTRLEN];
        inet_ntop(ip6 ? AF_INET6 : AF_INET, src_ip.bytes, src, sizeof(src));
        inet_ntop(ip6 ? AF_INET6 : AF_INET, dest_ip.bytes, dst, sizeof(dst));
        DLOGF("[%s] %s -> %s | payload: %u", tcp_hdr ? "TCP" : udp_hdr ? "UDP" : "other", src, dst, payload_len);
#endif
        uint16_t sport = udp_hdr ? ntohs(udp_hdr->SrcPort) : tcp_hdr ? ntohs(tcp_hdr->SrcPort) : 0;
        uint16_t dport = udp_hdr ? ntohs(udp_hdr->DstPort) : tcp_hdr ? ntohs(tcp_hdr->DstPort) : 0;
        if (web_flows && !addr.Outbound && tcp_hdr && (sport == 80 || sport == 443)) {
            WebTuple outbound = {dest_ip, src_ip, addr.Network.IfIdx, dport, sport};
            WebFlowObservePeer(web_flows, outbound, tcp_hdr, payload_len, GetTickCount64());
        }
        bool opening = tcp_hdr && tcp_hdr->Syn && !tcp_hdr->Ack;
        if (opening && addr.Outbound && applications) ApplicationTcpForget(applications, sport);
        if (opening && ip_hdr) NetworkNewFlow(&network, src4, dst4, sport, dport);
        bool dns_out = (udp_hdr || tcp_hdr) && addr.Outbound && dport == 53 &&
                       (ip6 ? NetworkResolver6(&network, addr.Network.IfIdx, dest_ip.bytes)
                            : NetworkResolver(&network, addr.Network.IfIdx, dst4));
        bool dns_in = (udp_hdr || tcp_hdr) && (!addr.Outbound || addr.Loopback) && sport == 53 &&
                      (ip6 ? NetworkResolver6(&network, addr.Network.IfIdx, src_ip.bytes)
                            : NetworkResolver(&network, addr.Network.IfIdx, src4));
        bool direct_dns = inspect_web && g_FiltrationEnabled && !network.managed_web;
        if (direct_dns && (dns_out || dns_in)) {
            LONG epoch = InterlockedCompareExchange(&g_FilterEpoch, 0, 0);
            if (epoch != dns_epoch) {
                WebFlowsReset(dns_flows);
                memset(pending, 0, 2 * DNS_PENDING_SLOTS * sizeof(*pending));
                dns_epoch = epoch;
            }
            if (tcp_hdr) {
                WebTuple tuple = {src_ip, dest_ip, addr.Network.IfIdx, sport, dport};
                WebTuple reverse = {dest_ip, src_ip, addr.Network.IfIdx, dport, sport};
                DnsConnection conn = {pending + DNS_PENDING_SLOTS, dns_in ? reverse : tuple, dns_in};
                AcquireSRWLockExclusive(&g_AllowlistLock);
                WebFlowVerdict verdict =
                    WebFlowDns(dns_flows, tuple, tcp_hdr, payload_ptr, payload_len, packet, recv_len, &addr,
                               allowed_dns_frame, &conn, SendPacket, handle, GetTickCount64());
                ReleaseSRWLockExclusive(&g_AllowlistLock);
                if (verdict == WEB_FLOW_ALLOW) {
                    SendPacket(handle, packet, recv_len, &addr);
                }
                continue;
            }
        }
        bool allow_dns = tcp_hdr && (dns_out || (addr.Loopback && dns_in));
        if (udp_hdr && (dns_out || dns_in)) {
            // Not char* cuz DNS packets contain binary data, not a null-terminated strings
            uint8_t* dns_data = (uint8_t*)payload_ptr;
            size_t dns_len = payload_len;

#ifdef DEBUG
            DLOGF("[DNS-PORT] Detected DNS packet, src: %u, dst: %u, dns_len: %zu",
                  ntohs(udp_hdr->SrcPort), ntohs(udp_hdr->DstPort), dns_len);
#endif

            if (dns_len >= DNS_MIN_REQ_LEN) {
                DnsPacket dns = DnsParse(dns_data, dns_len);

#ifdef DEBUG
                DLOGF("[DNS] valid: %d, domain: '%s', response: %s, answers: %u",
                      dns.is_valid, dns.question.domain,
                      dns.is_response ? "yes" : "no", dns.answer_count);
#endif

                if (!dns.is_valid || dns.question.domain[0] == '\0') {
                    if (direct_dns) {
                        continue;
                    }
                    goto filtering;
                }

                bool query = dns_out && !dns.is_response && dns.question.qclass == 1;
                bool canary =
                    query && g_FiltrationEnabled && !strcmp(dns.question.domain, "use-application-dns.net");
                bool refused = false;
                if (direct_dns && query) {
                    if (!DnsGetQuestionEnd(dns_data, dns_len)) {
                        continue;
                    }
                    AcquireSRWLockShared(&g_AllowlistLock);
                    refused = !WhitelistAllowsResolution(&g_Whitelist, &g_Blacklist, dns.question.domain);
                    ReleaseSRWLockShared(&g_AllowlistLock);
                }
                if (canary || refused) {
                    size_t q_end = DnsGetQuestionEnd(dns_data, dns_len);
                    if (!q_end) {
                        continue;
                    }

                    // Preserve Firefox's NXDOMAIN canary. REFUSED reports a policy decision for other names.
                    DnsHeader* response = (DnsHeader*)dns_data;
                    response->flags = htons((canary ? 0x8083 : 0x8085) | (dns.header.flags & 0x0100));
                    response->answer_count = 0;
                    response->authority_count = 0;
                    response->additional_count = 0;

                    UINT16 tmp_port = udp_hdr->SrcPort;
                    udp_hdr->SrcPort = udp_hdr->DstPort;
                    udp_hdr->DstPort = tmp_port;

                    udp_hdr->Length = htons((UINT16)(sizeof(*udp_hdr) + q_end));
                    UINT new_len = (UINT)(dns_data - (uint8_t*)packet + q_end);
                    if (ip6) {
                        memcpy(ip6->SrcAddr, dest_ip.bytes, 16);
                        memcpy(ip6->DstAddr, src_ip.bytes, 16);
                        ip6->Length = udp_hdr->Length;
                    } else {
                        ip_hdr->SrcAddr = htonl(dst4);
                        ip_hdr->DstAddr = htonl(src4);
                        ip_hdr->Length = htons((UINT16)new_len);
                    }
                    WINDIVERT_ADDRESS response_addr = addr;
                    response_addr.Outbound = addr.Loopback;
                    if (WinDivertHelperCalcChecksums(packet, new_len, &response_addr, 0) &&
                        SendPacket(handle, packet, new_len, &response_addr)) {
                        DLOGF("[DNS] %s for %s", canary ? "NXDOMAIN" : "REFUSED", dns.question.domain);
                    }
                    continue;
                }

                if (query) {
                    allow_dns =
                        dns_exchange(pending, &dns, false, src_ip, dest_ip, addr.Network.IfIdx, sport);
                    if (!direct_dns) {
                        allow_dns = true;
                    }
                } else if (dns_in && dns.is_response &&
                           dns_exchange(pending, &dns, true, dest_ip, src_ip, addr.Network.IfIdx, dport)) {
                    AcquireSRWLockExclusive(&g_AllowlistLock);
                    allow_dns = !direct_dns ||
                                WhitelistAllowsResolution(&g_Whitelist, &g_Blacklist, dns.question.domain);
                    if (allow_dns) {
                        learn_answers(&dns);
                    }
                    ReleaseSRWLockExclusive(&g_AllowlistLock);
                }
            }
            if (direct_dns && !allow_dns) {
                continue;
            }
        }

    filtering:
        if (g_FiltrationEnabled && addr.Outbound) {
            bool bootstrap = ip_hdr && (tcp_hdr || udp_hdr) &&
                NetworkBootstrap(&network, addr.Network.IfIdx, addr.Loopback, src4, dst4,
                                 tcp_hdr != NULL, sport, dport, payload_ptr, payload_len);
            bool closing = tcp_hdr && (tcp_hdr->Fin || tcp_hdr->Rst);
            if (tcp_hdr && bootstrap) {
                const ServiceIdentity *owner = dport == network.server_port && dst4 == network.server ?
                                               &network.backend : &network.server_service;
                bootstrap = NetworkServiceFlow(&network, src4, dst4, sport, dport, owner, closing);
            }
            if (network.managed_web && tcp_hdr && addr.Loopback &&
                dst4 == 0x7f000001 && dport == 28194)
                bootstrap = (!opening && NetworkServiceFlow(&network, dst4, src4, dport, sport,
                                                              &network.proxy, closing)) ||
                            NetworkServiceListening(&network.proxy, dst4, dport, false);
            if (ip_hdr && !bootstrap && tcp_hdr && tcp_hdr->Syn && tcp_hdr->Ack &&
                !payload_len && sport == network.server_port)
                bootstrap = NetworkServiceListening(&network.server_service, src4, sport, true);
            if (allow_dns || bootstrap || (ip6 && link_control6(ip6, icmp6, sport, dport, payload_len))) {
                SendPacket(handle, packet, recv_len, &addr);
                continue;
            }

            char domain_buf[MAX_DOMAIN_LEN] = {0};
            int port = tcp_hdr || udp_hdr ? (int)dport : RULE_NO_PORT;
            time_t now = time(NULL);
            bool application = applications && !network.managed_web && tcp_hdr && !addr.Loopback &&
                               ApplicationTcpAllowed(applications, src_ip, dest_ip, sport, dport);
            AcquireSRWLockShared(&g_AllowlistLock);
            int allowed;
            if (application && !application_excluded(dest_ip, port, now)) {
                allowed = 1;
            } else if (network.managed_web) {
                allowed = port != 80 && port != 443 &&
                    WhitelistAllowsRequest(&g_Whitelist, &g_Blacklist, NULL, dest_ip, port);
            } else if (inspect_web && (port == 80 || port == 443)) {
                LONG epoch = InterlockedCompareExchange(&g_FilterEpoch, 0, 0);
                if (epoch != web_epoch) {
                    WebFlowsReset(web_flows);
                    web_epoch = epoch;
                }
                /* Explicit IP-and-port grants retain endpoint semantics. */
                allowed = WhitelistAllowsRequest(&g_Whitelist, &g_Blacklist, NULL, dest_ip, port) &&
                    WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, dest_ip, port, now);
                if (!allowed && tcp_hdr) {
                    WebTuple tuple = {src_ip, dest_ip, addr.Network.IfIdx, sport, dport};
                    WebDestination dest = {dest_ip, port, now, reject_ech};
                    WebFlowVerdict verdict = WebFlowAccept(web_flows, tuple, tcp_hdr, payload_ptr, payload_len,
                        packet, recv_len, &addr, allowed_web_name, &dest, SendPacket, handle, GetTickCount64());
                    if (verdict == WEB_FLOW_HELD) {
                        ReleaseSRWLockShared(&g_AllowlistLock);
                        continue;
                    }
                    allowed = verdict == WEB_FLOW_ALLOW;
                }
            } else {
                allowed = WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, dest_ip, port, now);
            }
            if (!allowed) {
                const char* learned = IpAllowlistGetDomain(&g_IpAllowlist, dest_ip);
                if (learned) strncpy(domain_buf, learned, sizeof(domain_buf) - 1);
            }
            ReleaseSRWLockShared(&g_AllowlistLock);

            if (ip_hdr && !allowed && tcp_hdr && !opening && sport == network.server_port && network.server_service.process)
                allowed = NetworkServiceFlow(&network, src4, dst4, sport, dport, &network.server_service, closing);
            if (ip_hdr && !allowed && network.managed_web && tcp_hdr)
                allowed = NetworkServiceFlow(&network, src4, dst4, sport, dport, &network.proxy, closing);
            if (!allowed && tcp_hdr && addr.Loopback) {
                const IN6_ADDR local6 = IN6ADDR_LOOPBACK_INIT;
                IpAddress local = ip6 ? Ip6(&local6) : Ip4(INADDR_LOOPBACK);
                bool reply = tcp_hdr->Syn && tcp_hdr->Ack;
                allowed = IpEqual(src_ip, local) && IpEqual(dest_ip, local) &&
                    NetworkLocalSocketPair(ip6 != NULL, reply ? dport : sport, reply ? sport : dport,
                                           tcp_hdr->Syn && !payload_len);
            }
            if (!allowed) {
                // Format the destination only when actually logging a block,
                // and throttle per-destination to avoid log-lock saturation.
                if (should_log_block(dest_ip)) {
                    char dst[INET6_ADDRSTRLEN];
                    inet_ntop(ip6 ? AF_INET6 : AF_INET, dest_ip.bytes, dst, sizeof(dst));
                    if (domain_buf[0]) {
                        LOGB("Packet to %s blocked (domain: %s not whitelisted)", dst, domain_buf);
                    } else {
                        LOGB("Packet to %s blocked", dst);
                    }
                }
                continue;
            }
        }

        SendPacket(handle, packet, recv_len, &addr);
    }

    WebFlowsDestroy(web_flows);
    ApplicationTcpClose(applications);
    WebFlowsDestroy(dns_flows);
    NetworkPolicyClose(&network);
    free(pending);
    CloseHandle(recv_event);
    free(packet);
    WinDivertClose(handle);

    return STATUS_OK;
}

/**
 * @brief Service control handler for Windows Service.
 *
 * Handles service control messages (primarily stop request).
 *
 * @param[in] CtrlCode Control code from service manager.
 */
void WINAPI ServiceControlHandler(DWORD CtrlCode) {
    if (CtrlCode != SERVICE_CONTROL_STOP) return;
    AcquireSRWLockExclusive(&service_status_lock);
    if (g_ServiceStatus.dwCurrentState == SERVICE_RUNNING) {
        g_ServiceStatus.dwControlsAccepted = 0;
        g_ServiceStatus.dwCurrentState = SERVICE_STOP_PENDING;
        g_ServiceStatus.dwWaitHint = 5000;
        SetServiceStatus(g_StatusHandle, &g_ServiceStatus);
        SetEvent(g_ServiceStopEvent);
    }
    ReleaseSRWLockExclusive(&service_status_lock);
}

#define SERVICE_NAME "BigBrother Firewall"
#define UpdateServiceStatus() SetServiceStatus(g_StatusHandle, &g_ServiceStatus)

/**
 * @brief Starts service.
 *
 * Initializes the Windows service, loads whitelist, and starts
 * the firewall service thread.
 *
 * @param[in] argc Argument count.
 * @param[in] argv Argument vector.
 */
void WINAPI ServiceMain(DWORD argc, LPTSTR *argv) {
    DLOGF("[ServiceMain] Starting");
    g_StatusHandle = RegisterServiceCtrlHandler(SERVICE_NAME, ServiceControlHandler);
    if (!g_StatusHandle) {
        DLOGF("[ServiceMain] RegisterServiceCtrlHandler failed");
        return;
    }

    DLOGF("[ServiceMain] Handler registered");
    g_ServiceStatus.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    g_ServiceStatus.dwCurrentState = SERVICE_START_PENDING;
    g_ServiceStatus.dwControlsAccepted = 0;
    g_ServiceStatus.dwWin32ExitCode = NO_ERROR;
    g_ServiceStatus.dwServiceSpecificExitCode = 0;
    g_ServiceStatus.dwCheckPoint = 1;
    g_ServiceStatus.dwWaitHint = 5000;
    UpdateServiceStatus();

    DWORD error = ERROR_SERVICE_SPECIFIC_ERROR;
    HANDLE monitor = NULL;
    HANDLE packet = NULL;
    HANDLE ready = CreateEvent(NULL, TRUE, FALSE, NULL);
    g_ServiceStopEvent = CreateEvent(NULL, TRUE, FALSE, NULL);
    resolve_policy_event = CreateEvent(NULL, TRUE, TRUE, NULL);
    if (!ready || !g_ServiceStopEvent || !resolve_policy_event) goto stopped;
    if (load_initial_policy() != STATUS_OK) {
        g_ServiceStatus.dwServiceSpecificExitCode = STATUS_FAILED_TO_READ_WHITELIST;
        goto stopped;
    }

    monitor = CreateThread(NULL, 0, bb_watch_backend, g_ServiceStopEvent, 0, NULL);
    if (!monitor || IpcStart(g_ServiceStopEvent) != 0) goto stopped;
    packet = CreateThread(NULL, 0, FirewallServiceThread, ready, 0, NULL);
    if (!packet) goto stopped;
    HANDLE init[] = {g_ServiceStopEvent, packet, ready};
    DWORD state = WaitForMultipleObjects(3, init, FALSE, INFINITE);
    if (state != WAIT_OBJECT_0 + 2) goto stopped;

    AcquireSRWLockExclusive(&service_status_lock);
    g_ServiceStatus.dwControlsAccepted = SERVICE_ACCEPT_STOP;
    g_ServiceStatus.dwCurrentState = SERVICE_RUNNING;
    g_ServiceStatus.dwCheckPoint = 0;
    g_ServiceStatus.dwWaitHint = 0;
    UpdateServiceStatus();
    ReleaseSRWLockExclusive(&service_status_lock);
    HANDLE work[] = {packet, resolve_policy_event};
    while (WaitForMultipleObjects(2, work, FALSE, INFINITE) == WAIT_OBJECT_0 + 1) {
        ResetEvent(resolve_policy_event);
        resolve_policy(false);
    }
    WaitForSingleObject(packet, INFINITE);
    GetExitCodeThread(packet, &error);

stopped:
    if (g_ServiceStopEvent) SetEvent(g_ServiceStopEvent);
    DWORD ipc_error = IpcStop();
    if (ipc_error != ERROR_SUCCESS) error = ipc_error;
    if (packet) {
        WaitForSingleObject(packet, INFINITE);
        CloseHandle(packet);
    }
    if (monitor) {
        WaitForSingleObject(monitor, INFINITE);
        CloseHandle(monitor);
    }
    if (resolve_policy_event) CloseHandle(resolve_policy_event);
    resolve_policy_event = NULL;
    if (ready) CloseHandle(ready);
    AcquireSRWLockExclusive(&service_status_lock);
    g_ServiceStatus.dwControlsAccepted = 0;
    g_ServiceStatus.dwCurrentState = SERVICE_STOPPED;
    g_ServiceStatus.dwWin32ExitCode = error;
    if (error == ERROR_SERVICE_SPECIFIC_ERROR && !g_ServiceStatus.dwServiceSpecificExitCode)
        g_ServiceStatus.dwServiceSpecificExitCode = STATUS_INITIALIZATION_FAILED;
    if (g_ServiceStopEvent) CloseHandle(g_ServiceStopEvent);
    g_ServiceStopEvent = NULL;
    UpdateServiceStatus();
    ReleaseSRWLockExclusive(&service_status_lock);
}

/**
 * @brief App entry point.
 *
 * @return Exit code.
 */
int main(int argc, char** argv) {
    if (argc == 2 && strcmp(argv[1], "--version") == 0) {
        printf("BigBrother Firewall %s\n", BB_VERSION);
        return 0;
    }
    init_paths();
    log_init_async(LOG_BUFFER_SIZE);
    init_logging();
    
    LOGF("[Firewall] Started, version %s", BB_VERSION);
    
    SERVICE_TABLE_ENTRY serviceTable[] = {
        {SERVICE_NAME, ServiceMain},
        {NULL, NULL}
    };

    StartServiceCtrlDispatcher(serviceTable);
    log_shutdown();

    WhitelistFree(&g_Whitelist);
    WhitelistFree(&g_Blacklist);
    IpAllowlistFree(&g_IpAllowlist);
    IpAllowlistFree(&g_IpBlocklist);
    return 0;
}
