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
#include "../include/common.h"
#include "../include/allowlist.h"
#include "../include/dns.h"
#include "../include/ipc.h"
#include "log/log.h"
#include "version.h"
#include "backend_lifetime.h"

SERVICE_STATUS g_ServiceStatus = {0};
SERVICE_STATUS_HANDLE g_StatusHandle = NULL;
HANDLE g_ServiceStopEvent = NULL;
static SRWLOCK service_status_lock = SRWLOCK_INIT;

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



/** @brief Resolved IPv4 address with its originating domain and allow/exception classification. */
typedef struct {
    uint32_t ip;
    int is_exception;
    char domain[MAX_DOMAIN_LEN];
} PreResolvedIp;

void PreResolveWhitelist(void) {
    if (!g_FiltrationEnabled) return;

    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return;

    // Snapshot domains under the shared lock: cheap and non-blocking, and
    // protects against a concurrent whitelist reload freeing the entries array.
    typedef struct {
        char domain[MAX_DOMAIN_LEN];
        int is_exception;
    } PreResolveDomain;
    PreResolveDomain* doms = NULL;
    size_t dom_count = 0;
    size_t dom_cap = 0;

    AcquireSRWLockShared(&g_AllowlistLock);
    for (int list = 0; list < 2; list++) {
        const Whitelist* wl = list == 0 ? &g_Whitelist : &g_Blacklist;
        for (size_t i = 0; i < wl->count; i++) {
            const char* domain = wl->entries[i].domain;
            if (domain[0] == '*' || domain[0] == '"') continue;

            if (dom_count == dom_cap) {
                size_t new_cap = dom_cap > 0 ? dom_cap * 2 : 64;
                PreResolveDomain* tmp = realloc(doms, new_cap * sizeof(PreResolveDomain));
                if (!tmp) {
                    ReleaseSRWLockShared(&g_AllowlistLock);
                    free(doms);
                    WSACleanup();
                    return;
                }
                doms = tmp;
                dom_cap = new_cap;
            }
            strncpy(doms[dom_count].domain, domain, MAX_DOMAIN_LEN - 1);
            doms[dom_count].domain[MAX_DOMAIN_LEN - 1] = '\0';
            doms[dom_count].is_exception = list == 1;
            dom_count++;
        }
    }
    ReleaseSRWLockShared(&g_AllowlistLock);

    // Resolve domains WITHOUT holding the allowlist lock: getaddrinfo is a
    // blocking network call and must not stall the packet thread.
    PreResolvedIp* ips = NULL;
    size_t ip_count = 0;
    size_t ip_cap = 0;
    int resolved = 0;
    int blocked = 0;

    for (size_t i = 0; i < dom_count; i++) {
        if (g_ServiceStopEvent && WaitForSingleObject(g_ServiceStopEvent, 0) == WAIT_OBJECT_0) break;
        ADDRINFOEXW hints;
        memset(&hints, 0, sizeof(hints));
        hints.ai_family = AF_INET;
        hints.ai_socktype = SOCK_STREAM;

        wchar_t host[MAX_DOMAIN_LEN];
        if (!MultiByteToWideChar(CP_ACP, 0, doms[i].domain, -1, host, MAX_DOMAIN_LEN)) continue;
        PADDRINFOEXW result = NULL;
        struct timeval timeout = {2, 0};
        int ret = GetAddrInfoExW(host, NULL, NS_ALL, NULL, &hints, &result, &timeout, NULL, NULL, NULL);
        if (ret != 0 || !result) continue;

        for (PADDRINFOEXW rp = result; rp; rp = rp->ai_next) {
            if (rp->ai_family == AF_INET) {
                struct sockaddr_in* sin = (struct sockaddr_in*)rp->ai_addr;
                uint32_t ip = ntohl(sin->sin_addr.s_addr);

                if (ip_count == ip_cap) {
                    size_t new_cap = ip_cap > 0 ? ip_cap * 2 : 64;
                    PreResolvedIp* tmp = realloc(ips, new_cap * sizeof(PreResolvedIp));
                    if (!tmp) {
                        FreeAddrInfoExW(result);
                        goto done;
                    }
                    ips = tmp;
                    ip_cap = new_cap;
                }
                ips[ip_count].ip = ip;
                ips[ip_count].is_exception = doms[i].is_exception;
                strncpy(ips[ip_count].domain, doms[i].domain, MAX_DOMAIN_LEN - 1);
                ips[ip_count].domain[MAX_DOMAIN_LEN - 1] = '\0';
                ip_count++;
                if (doms[i].is_exception) blocked++; else resolved++;
            }
        }
        FreeAddrInfoExW(result);
    }

    // Apply resolved IPs under the exclusive lock (cheap, non-blocking).
    // Re-validate each domain against the CURRENT whitelist first: a reload or
    // SET_WHITELIST may have landed between the snapshot and this point, so
    // domains removed in the meantime must not be (re)allowed.
    AcquireSRWLockExclusive(&g_AllowlistLock);
    for (size_t i = 0; i < ip_count; i++) {
        int still_valid;
        if (ips[i].is_exception) {
            still_valid = 0;
            for (size_t w = 0; w < g_Blacklist.count; w++) {
                if (DnsCheckDomainLower(ips[i].domain, g_Blacklist.entries[w].pattern_lower)) {
                    still_valid = 1;
                    break;
                }
            }

            if (still_valid) {
                IpAllowlistAdd(&g_IpBlocklist, ips[i].ip, ips[i].domain, IP_BLOCKLIST_TTL);
            }
        } else {
            still_valid = 0;
            for (size_t w = 0; w < g_Whitelist.count; w++) {
                if (DnsCheckDomainLower(ips[i].domain, g_Whitelist.entries[w].pattern_lower)) {
                    still_valid = 1;
                    break;
                }
            }

            if (still_valid) {
                IpAllowlistAdd(&g_IpAllowlist, ips[i].ip, ips[i].domain, 300);
            }
        }
    }
    ReleaseSRWLockExclusive(&g_AllowlistLock);

done:
    free(ips);
    free(doms);
    WSACleanup();
    if (resolved > 0) {
        LOGF("[INFO] Pre-resolved %d IPs for whitelisted domains", resolved);
    }
    if (blocked > 0) {
        LOGF("[INFO] Pre-resolved %d IPs for exception rules", blocked);
    }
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

    LOGF("[INFO] Loaded %zu whitelisted domains, %zu exception rules, and %zu IPs",
          g_Whitelist.count, g_Blacklist.count, g_IpAllowlist.count);

    return STATUS_OK;
}

/** @brief Create the first empty policy without ever replacing an existing policy file. */
static int load_initial_policy(void) {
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
    uint32_t ip;
    DWORD last_log_ms;
} BlockLogEntry;

/**
 * @brief Rate-limit repeated blocked destinations using a bounded round-robin cache.
 * @param dest_ip Destination address used as an opaque key; callers must use consistent byte order.
 * @return 1 if this destination should be logged now, 0 within BLOCK_LOG_INTERVAL_MS of its last log.
 * @pre Called only by the packet-processing thread; the static cache is not synchronized.
 */
static int should_log_block(uint32_t dest_ip) {
    static BlockLogEntry entries[BLOCK_LOG_SLOTS];
    static int initialized = 0;
    static size_t next = 0;
    if (!initialized) {
        for (size_t i = 0; i < BLOCK_LOG_SLOTS; i++) entries[i].ip = 0;
        initialized = 1;
    }

    DWORD now = GetTickCount();
    for (size_t i = 0; i < BLOCK_LOG_SLOTS; i++) {
        if (entries[i].ip == dest_ip) {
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
    PWINDIVERT_TCPHDR tcp_hdr = NULL;
    PWINDIVERT_UDPHDR udp_hdr = NULL;

    // payload_ptr is set by WinDivertHelperParsePacket to point into the packet
    // buffer; payload_len holds the parsed payload size (DNS payloads < 512 bytes).
    void* payload_ptr = NULL;
    UINT payload_len = 0;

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
        tcp_hdr = NULL;
        udp_hdr = NULL;

        BOOL ok = WinDivertHelperParsePacket(
            packet, recv_len,
            &ip_hdr,
            NULL,
            NULL,
            NULL, NULL,
            &tcp_hdr,
            &udp_hdr,
            (void*)&payload_ptr, &payload_len,
            NULL, NULL
        );

        if (addr.IPv6) {
            // IPv6 passes without whitelist checks when the client opts out.
            if (!g_FiltrationEnabled || !addr.Outbound ||
                !InterlockedCompareExchange(&g_BlockIpv6, 0, 0)) {
                SendPacket(handle, packet, recv_len, &addr);
            }
            continue;
        }

        if (!ok || ip_hdr == NULL) {
            SendPacket(handle, packet, recv_len, &addr);
            continue;
        }

#ifdef DEBUG
        char src[16], dst[16];
        inet_ntop(AF_INET, &ip_hdr->SrcAddr, src, sizeof(src));
        inet_ntop(AF_INET, &ip_hdr->DstAddr, dst, sizeof(dst));
        if (udp_hdr) {
            DLOGF("[UDP] %s -> %s | src: %u; dst: %u | payload: %u",
                  src, dst, ntohs(udp_hdr->SrcPort), ntohs(udp_hdr->DstPort), payload_len);
        } else if (tcp_hdr) {
            DLOGF("[TCP] %s -> %s | src: %u; dst: %u | payload: %u",
                  src, dst, ntohs(tcp_hdr->SrcPort), ntohs(tcp_hdr->DstPort), payload_len);
        }
#endif

        if (udp_hdr && (ntohs(udp_hdr->DstPort) == 53 || ntohs(udp_hdr->SrcPort) == 53)) {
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
                    goto filtering;
                }

                if (g_FiltrationEnabled && addr.Outbound &&
                    ntohs(udp_hdr->DstPort) == 53 && !dns.is_response &&
                    dns.header.question_count == 1 && dns.question.qclass == 1 &&
                    strcmp(dns.question.domain, "use-application-dns.net") == 0) {
                    size_t q_end = DnsGetQuestionEnd(dns_data, dns_len);
                    if (q_end == 0) goto filtering;

                    // Firefox's automatic DoH mode requires a negative canary result.
                    DnsHeader* response = (DnsHeader*)dns_data;
                    response->flags = htons(0x8083 | (dns.header.flags & 0x0100));
                    response->answer_count = 0;
                    response->authority_count = 0;
                    response->additional_count = 0;

                    UINT32 tmp_ip = ip_hdr->SrcAddr;
                    ip_hdr->SrcAddr = ip_hdr->DstAddr;
                    ip_hdr->DstAddr = tmp_ip;
                    UINT16 tmp_port = udp_hdr->SrcPort;
                    udp_hdr->SrcPort = udp_hdr->DstPort;
                    udp_hdr->DstPort = tmp_port;

                    udp_hdr->Length = htons((UINT16)(sizeof(*udp_hdr) + q_end));
                    UINT new_len = (UINT)(dns_data - (uint8_t*)packet + q_end);
                    ip_hdr->Length = htons((UINT16)new_len);
                    WINDIVERT_ADDRESS response_addr = addr;
                    response_addr.Outbound = 0;
                    if (WinDivertHelperCalcChecksums(packet, new_len, &response_addr, 0) &&
                        SendPacket(handle, packet, new_len, &response_addr)) {
                        DLOGF("[DNS-SPOOF] NXDOMAIN for %s", dns.question.domain);
                    }
                    DnsFree(&dns);
                    continue;
                }

                // Only process DNS responses (not queries) with answer records
                if (!dns.is_response || dns.answer_count == 0) {
                    goto filtering;
                }

                int domain_whitelisted = 0;
                int domain_excepted = 0;

                // Single lock acquisition: check whitelist/blacklist membership
                // then apply the allowlist/blocklist changes atomically.
                AcquireSRWLockExclusive(&g_AllowlistLock);

                for (size_t w = 0; w < g_Whitelist.count; w++) {
                    if (DnsCheckDomainLower(dns.question.domain, g_Whitelist.entries[w].pattern_lower)) {
                        domain_whitelisted = 1;
                        break;
                    }
                }

                for (size_t w = 0; w < g_Blacklist.count; w++) {
                    if (DnsCheckDomainLower(dns.question.domain, g_Blacklist.entries[w].pattern_lower)) {
                        domain_excepted = 1;
                        break;
                    }
                }

                // Keep both associations: an exception may cover only some ports.
                if (g_FiltrationEnabled && domain_whitelisted) {
                    for (uint32_t i = 0; i < dns.answer_count; i++) {
                        for (uint32_t j = 0; j < dns.answers[i].ip_count; j++) {
                            IpAllowlistAdd(&g_IpAllowlist, dns.answers[i].ips[j], dns.question.domain, dns.answers[i].ttl);
                        }
                    }
                }
                if (domain_excepted) {
                    for (uint32_t i = 0; i < dns.answer_count; i++) {
                        for (uint32_t j = 0; j < dns.answers[i].ip_count; j++) {
                            IpAllowlistAdd(&g_IpBlocklist, dns.answers[i].ips[j], dns.question.domain, IP_BLOCKLIST_TTL);
                        }
                    }
                }
                ReleaseSRWLockExclusive(&g_AllowlistLock);

            filtering:
                DnsFree(&dns);
            }
        }

        // IP header fields are in network byte order, convert to host for comparisons
        uint32_t src_ip = ntohl(ip_hdr->SrcAddr);
        uint32_t dest_ip = ntohl(ip_hdr->DstAddr);

        /*
         * Blocking logic:
         * - Only block outbound packets (inbound are always allowed)
         * - Allow DNS queries (UDP port 53) so we can resolve domains
         * - Allow packets to local IP ranges (127.x.x.x, 192.168.x.x, 10.x.x.x, 172.16-31.x.x)
         * - Allow packets to IPs that were resolved from whitelisted domains
         * - Block everything else
         */
        // Track stats for diagnostics
        static int packet_count = 0;
        static int blocked_count = 0;
        packet_count++;

        // is_local is only needed when filtration is active, so compute it
        // lazily instead of on every packet.
        int is_local = 0;
        if (g_FiltrationEnabled && addr.Outbound) {
            int is_local_src = ((src_ip & 0xFF000000) == 0x7F000000) ||
                ((src_ip & 0xFFF00000) == 0xAC100000) || ((src_ip & 0xFFFF0000) == 0xC0A80000) ||
                ((src_ip & 0xFF000000) == 0x0A000000);
            int is_local_dst = ((dest_ip & 0xFF000000) == 0x7F000000) ||
                ((dest_ip & 0xFFF00000) == 0xAC100000) || ((dest_ip & 0xFFFF0000) == 0xC0A80000) ||
                ((dest_ip & 0xFF000000) == 0x0A000000);
            is_local = is_local_src && is_local_dst;
        }

        if (g_FiltrationEnabled && addr.Outbound && !is_local) {
            int is_dns_udp = (udp_hdr && (ntohs(udp_hdr->DstPort) == 53));
            int is_dns_tcp = (tcp_hdr && (ntohs(tcp_hdr->DstPort) == 53));
            int is_discovery = (udp_hdr && (ntohs(udp_hdr->SrcPort) == 42069 || ntohs(udp_hdr->DstPort) == 42069));
            if (is_dns_udp || is_dns_tcp || is_discovery) {
                SendPacket(handle, packet, recv_len, &addr);
                continue;
            }

            char domain_buf[MAX_DOMAIN_LEN] = {0};
            int port = tcp_hdr ? ntohs(tcp_hdr->DstPort) : udp_hdr ? ntohs(udp_hdr->DstPort) : RULE_NO_PORT;
            time_t now = time(NULL);
            AcquireSRWLockShared(&g_AllowlistLock);
            int allowed = WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist,
                                          &g_IpBlocklist, dest_ip, port, now);
            if (!allowed) {
                const char* learned = IpAllowlistGetDomain(&g_IpAllowlist, dest_ip);
                if (learned) strncpy(domain_buf, learned, sizeof(domain_buf) - 1);
            }
            ReleaseSRWLockShared(&g_AllowlistLock);

            if (!allowed) {
                blocked_count++;
                // Format the destination only when actually logging a block,
                // and throttle per-destination to avoid log-lock saturation.
                if (should_log_block(dest_ip)) {
                    char dst[16];
                    inet_ntop(AF_INET, &ip_hdr->DstAddr, dst, sizeof(dst));
                    if (domain_buf[0]) {
                        LOGB("Packet to %s blocked (domain: %s not whitelisted)", dst, domain_buf);
                    } else {
                        LOGB("Packet to %s blocked", dst);
                    }
                }
                continue;
            }
        }

        if (packet_count % 100 == 0) {
            AcquireSRWLockShared(&g_AllowlistLock);
            DLOGF("[STATS] processed=%d blocked=%d allowlist=%zu whitelist=%zu blacklist=%zu outbound=%d local=%d",
                  packet_count, blocked_count, g_IpAllowlist.count, g_Whitelist.count, g_Blacklist.count,
                  addr.Outbound, is_local);
            ReleaseSRWLockShared(&g_AllowlistLock);
        }

        SendPacket(handle, packet, recv_len, &addr);
    }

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
    if (!ready || !g_ServiceStopEvent) goto stopped;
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
    PreResolveWhitelist();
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
