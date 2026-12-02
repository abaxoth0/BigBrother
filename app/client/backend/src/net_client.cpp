/**
 * @file net_client.cpp
 * @brief IPv4 adapter selection and UDP server discovery.
 */

#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>

#include "../include/net_client.h"
#include "../include/ipc_daemon.h"
#include <log/log.h>

#include <windows.h>
#include <stdlib.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

// ---------------------------------------------------------------------------
// Local IP helper
// ---------------------------------------------------------------------------

int GetLocalIp(const char* server_ip, char* buffer, size_t buffer_size) {
    if (!buffer || buffer_size == 0) return -1;
    buffer[0] = '\0';

    WSADATA wsaData;
    if (WSAStartup(MAKEWORD(2, 2), &wsaData) != 0)
        return -1;

    int ret = -1;

    if (server_ip && server_ip[0]) {
        SOCKET sock = socket(AF_INET, SOCK_DGRAM, 0);
        if (sock != INVALID_SOCKET) {
            struct sockaddr_in addr;
            addr.sin_family = AF_INET;
            addr.sin_port = htons(445);
            addr.sin_addr.s_addr = inet_addr(server_ip);

            if (connect(sock, (struct sockaddr*)&addr, sizeof(addr)) == 0) {
                struct sockaddr_in local_addr;
                int len = sizeof(local_addr);
                if (getsockname(sock, (struct sockaddr*)&local_addr, &len) == 0) {
                    char* ip = inet_ntoa(local_addr.sin_addr);
                    if (ip) {
                        strncpy(buffer, ip, buffer_size - 1);
                        buffer[buffer_size - 1] = '\0';
                        ret = 0;
                    }
                }
            }
            closesocket(sock);
        }
    }

    if (ret != 0) {
        char hostname[256];
        if (gethostname(hostname, sizeof(hostname)) == 0) {
            struct addrinfo hints, *res = NULL;
            memset(&hints, 0, sizeof(hints));
            hints.ai_family = AF_INET;
            hints.ai_socktype = SOCK_STREAM;
            if (getaddrinfo(hostname, NULL, &hints, &res) == 0 && res) {
                struct sockaddr_in* sa = (struct sockaddr_in*)res->ai_addr;
                char* ip = inet_ntoa(sa->sin_addr);
                if (ip) {
                    strncpy(buffer, ip, buffer_size - 1);
                    buffer[buffer_size - 1] = '\0';
                    ret = 0;
                }
                freeaddrinfo(res);
            }
        }
    }

    WSACleanup();
    return ret;
}

// ---------------------------------------------------------------------------
// Port and discovery toggle
// ---------------------------------------------------------------------------

int get_server_port(void) {
    char buf[16] = {};
    if (ini_get_string("server", "port", buf, sizeof(buf)) && buf[0]) {
        int p = atoi(buf);
        if (p > 0 && p < 65536) return p;
    }
    return 1984;
}

int is_discovery_enabled(void) {
    char buf[8] = {};
    if (ini_get_string("discovery", "enabled", buf, sizeof(buf)) && buf[0]) {
        return buf[0] == '1' || buf[0] == 't' || buf[0] == 'y';
    }
    return 1;
}

// ---------------------------------------------------------------------------
// Network adapter enumeration
// ---------------------------------------------------------------------------

/**
 * @brief Pack four decimal IPv4 components into a host-order integer; return zero if parsing fails.
 * @pre Input components are valid octets; this helper does not validate their range.
 */
static uint32_t parse_ip(const char* str) {
    unsigned int a, b, c, d;
    if (sscanf(str, "%u.%u.%u.%u", &a, &b, &c, &d) == 4)
        return (a << 24) | (b << 16) | (c << 8) | d;
    return 0;
}

/** @brief Count leading one bits in a host-order subnet mask; assumes a contiguous mask. */
static int mask_to_prefix(uint32_t mask) {
    int p = 0;
    while (mask & 0x80000000) { p++; mask <<= 1; }
    return p;
}

/**
 * @brief Find an active IPv4 adapter whose first gateway matches gateway_str.
 * Optional outputs receive address text and host-order address/mask values.
 * @return 1 if found, 0 on no match or enumeration/allocation failure.
 */
static int find_adapter_by_gateway(const char* gateway_str, char* ip_str, size_t ip_size, uint32_t* out_ip, uint32_t* out_mask) {
    uint32_t target_gw = parse_ip(gateway_str);
    if (!target_gw) return 0;

    ULONG buf_len = 0;
    GetAdaptersAddresses(AF_INET, GAA_FLAG_INCLUDE_GATEWAYS, NULL, NULL, &buf_len);
    if (buf_len == 0) return 0;

    IP_ADAPTER_ADDRESSES* adapters = (IP_ADAPTER_ADDRESSES*)malloc(buf_len);
    if (!adapters) return 0;

    ULONG ret = GetAdaptersAddresses(AF_INET, GAA_FLAG_INCLUDE_GATEWAYS, NULL, adapters, &buf_len);
    if (ret != NO_ERROR) { free(adapters); return 0; }

    int found = 0;
    for (IP_ADAPTER_ADDRESSES* a = adapters; a; a = a->Next) {
        if (a->OperStatus != IfOperStatusUp) continue;
        if (a->FirstUnicastAddress == NULL) continue;
        if (a->FirstGatewayAddress == NULL || a->FirstGatewayAddress->Address.lpSockaddr == NULL) {
            struct sockaddr_in* usin = (struct sockaddr_in*)a->FirstUnicastAddress->Address.lpSockaddr;
            if (usin) {
                uint32_t uip = ntohl(usin->sin_addr.s_addr);
                LOGF("[Discovery] Adapter %u.%u.%u.%u: no gateway",
                     (uip >> 24) & 0xFF, (uip >> 16) & 0xFF, (uip >> 8) & 0xFF, uip & 0xFF);
            }
            continue;
        }

        struct sockaddr_in* gw_sin = (struct sockaddr_in*)a->FirstGatewayAddress->Address.lpSockaddr;
        if (!gw_sin) continue;
        uint32_t gw_ip = ntohl(gw_sin->sin_addr.s_addr);
        LOGF("[Discovery] Adapter gw=%u.%u.%u.%u, target=%u.%u.%u.%u",
             (gw_ip >> 24) & 0xFF, (gw_ip >> 16) & 0xFF, (gw_ip >> 8) & 0xFF, gw_ip & 0xFF,
             (target_gw >> 24) & 0xFF, (target_gw >> 16) & 0xFF, (target_gw >> 8) & 0xFF, target_gw & 0xFF);
        if (gw_ip != target_gw) continue;

        SOCKET_ADDRESS* saddr = &a->FirstUnicastAddress->Address;
        struct sockaddr_in* sin = (struct sockaddr_in*)saddr->lpSockaddr;
        if (!sin) continue;
        uint32_t ip = ntohl(sin->sin_addr.s_addr);
        if (ip == 0x7f000001) continue;

        if (ip_str)
            snprintf(ip_str, ip_size, "%u.%u.%u.%u", (ip >> 24) & 0xFF, (ip >> 16) & 0xFF, (ip >> 8) & 0xFF, ip & 0xFF);
        if (out_ip) *out_ip = ip;
        if (out_mask) {
            ULONG prefix = a->FirstUnicastAddress->OnLinkPrefixLength;
            *out_mask = prefix ? (0xFFFFFFFF << (32 - prefix)) : 0x00FFFFFF;
        }
        found = 1;
        break;
    }

    free(adapters);
    return found;
}

// ---------------------------------------------------------------------------
// Virtual adapter detection & local IP check
// ---------------------------------------------------------------------------

/**
 * @brief Search a wide string using ASCII-only case folding.
 * @return Borrowed pointer to the first match, haystack for an empty needle, or NULL for no match/null input.
 */
static const WCHAR* wcsistr(const WCHAR* haystack, const WCHAR* needle) {
    if (!haystack || !needle) return NULL;
    size_t needle_len = wcslen(needle);
    if (needle_len == 0) return haystack;
    size_t haystack_len = wcslen(haystack);
    if (needle_len > haystack_len) return NULL;
    for (size_t i = 0; i <= haystack_len - needle_len; i++) {
        size_t j;
        for (j = 0; j < needle_len; j++) {
            WCHAR h = haystack[i + j];
            WCHAR n = needle[j];
            if (h >= L'A' && h <= L'Z') h += L'a' - L'A';
            if (n >= L'A' && n <= L'Z') n += L'a' - L'A';
            if (h != n) break;
        }
        if (j == needle_len) return haystack + i;
    }
    return NULL;
}

/** @brief Recognize virtual adapters from common description keywords using ASCII case folding. */
static int is_virtual_adapter(const IP_ADAPTER_ADDRESSES* a) {
    if (!a || !a->Description) return 0;
    static const WCHAR* keywords[] = {
        L"hyper-v",
        L"virtual",
        L"vmware",
        L"vbox",
    };
    for (int i = 0; i < (int)(sizeof(keywords) / sizeof(keywords[0])); i++) {
        if (wcsistr(a->Description, keywords[i])) return 1;
    }
    return 0;
}

int GetAllBroadcastAddresses(char* ip_str, size_t ip_size, char* bcast_out, size_t bcast_size) {
    if (ip_str) ip_str[0] = '\0';
    if (bcast_out) bcast_out[0] = '\0';

    int discovery_enabled = is_discovery_enabled();
    if (!discovery_enabled) {
        LOGF("[Discovery] Discovery is disabled in config, detecting local IP only");
    }

    // Check if manual network config is enabled
    char auto_buf[8] = {};
    int auto_mode = 1;
    if (ini_get_string("network", "auto", auto_buf, sizeof(auto_buf)) && auto_buf[0])
        auto_mode = (auto_buf[0] == '1' || auto_buf[0] == 't' || auto_buf[0] == 'y');

    if (!auto_mode) {
        char gw_buf[64] = {0}, mask_buf[64] = {};
        ini_get_string("network", "gateway", gw_buf, sizeof(gw_buf));
        ini_get_string("network", "mask", mask_buf, sizeof(mask_buf));

        if (gw_buf[0] && mask_buf[0]) {
            uint32_t ip = 0, adapter_mask = 0;
            if (find_adapter_by_gateway(gw_buf, ip_str, ip_size, &ip, &adapter_mask)) {
                uint32_t manual_mask = parse_ip(mask_buf);
                uint32_t prefix = manual_mask ? mask_to_prefix(manual_mask) : 24;
                uint32_t mask_val = (0xFFFFFFFF << (32 - prefix));
                uint32_t bcast = ip | ~mask_val;
                snprintf(bcast_out, bcast_size, "%u.%u.%u.%u\n",
                    (bcast >> 24) & 0xFF, (bcast >> 16) & 0xFF, (bcast >> 8) & 0xFF, bcast & 0xFF);
                LOGF("[Discovery] Manual network: gw=%s mask=%s -> broadcast %s", gw_buf, mask_buf, bcast_out);
                return 1;
            }
            LOGF("[Discovery] No adapter found for gateway %s", gw_buf);
        }
        return 0;
    }

    ULONG buf_len = 0;
    GetAdaptersAddresses(AF_INET, GAA_FLAG_INCLUDE_GATEWAYS, NULL, NULL, &buf_len);
    if (buf_len == 0) return 0;

    IP_ADAPTER_ADDRESSES* adapters = (IP_ADAPTER_ADDRESSES*)malloc(buf_len);
    if (!adapters) return 0;

    ULONG ret = GetAdaptersAddresses(AF_INET, GAA_FLAG_INCLUDE_GATEWAYS, NULL, adapters, &buf_len);
    if (ret != NO_ERROR) {
        free(adapters);
        return 0;
    }

    int count = 0;
    char* out = bcast_out;
    size_t remaining = bcast_size;

    for (IP_ADAPTER_ADDRESSES* a = adapters; a; a = a->Next) {
        if (a->OperStatus != IfOperStatusUp) continue;
        if (a->FirstUnicastAddress == NULL) continue;
        if (a->FirstGatewayAddress == NULL || a->FirstGatewayAddress->Address.lpSockaddr == NULL) continue;
        if (is_virtual_adapter(a)) continue;

        SOCKET_ADDRESS* saddr = &a->FirstUnicastAddress->Address;
        struct sockaddr_in* sin = (struct sockaddr_in*)saddr->lpSockaddr;
        if (!sin) continue;

        ULONG ip = ntohl(sin->sin_addr.s_addr);
        if (ip == 0x7f000001) continue;

        if (discovery_enabled) {
            ULONG prefix = a->FirstUnicastAddress->OnLinkPrefixLength;
            ULONG mask_val = prefix ? (0xFFFFFFFF << (32 - prefix)) : 0x00FFFFFF;
            ULONG bcast = ip | ~mask_val;

            if (out && remaining > 0) {
                int written = snprintf(out, remaining, "%lu.%lu.%lu.%lu\n",
                    (bcast >> 24) & 0xFF, (bcast >> 16) & 0xFF, (bcast >> 8) & 0xFF, bcast & 0xFF);
                if (written > 0 && written < (int)remaining) {
                    out += written;
                    remaining -= written;
                    count++;
                }
            }
        }
    }

    free(adapters);

    if (count == 0 && discovery_enabled && bcast_out && bcast_size > 0) {
        snprintf(bcast_out, bcast_size, "255.255.255.255\n");
        count = 1;
    }

    return count;
}

// ---------------------------------------------------------------------------
// UDP broadcast discovery
// ---------------------------------------------------------------------------

int DiscoverServers(const char* bcast_list, int port, int timeout_ms, char* out, size_t out_size) {
    if (!out || out_size == 0) return 0;
    out[0] = '\0';

    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return 0;

    SOCKET sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock == INVALID_SOCKET) {
        WSACleanup();
        return 0;
    }

    int bcast_opt = 1;
    setsockopt(sock, SOL_SOCKET, SO_BROADCAST, (const char*)&bcast_opt, sizeof(bcast_opt));
    int reuse = 1;
    setsockopt(sock, SOL_SOCKET, SO_REUSEADDR, (const char*)&reuse, sizeof(reuse));

    DWORD rcv_timeout = timeout_ms > 0 ? timeout_ms : DISCOVERY_TIMEOUT_MS;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&rcv_timeout, sizeof(rcv_timeout));

    struct sockaddr_in bind_addr;
    memset(&bind_addr, 0, sizeof(bind_addr));
    bind_addr.sin_family = AF_INET;
    bind_addr.sin_addr.s_addr = INADDR_ANY;
    bind_addr.sin_port = htons(42068);
    if (bind(sock, (struct sockaddr*)&bind_addr, sizeof(bind_addr)) == SOCKET_ERROR) {
        LOGF("[Discovery] bind() failed: %lu", (unsigned long)WSAGetLastError());
        closesocket(sock);
        WSACleanup();
        return 0;
    }

    char request[128];
    snprintf(request, sizeof(request), "%s\n1\n", DISCOVERY_MAGIC);

    LOGF("[Discovery] Broadcast list: %s", bcast_list ? bcast_list : "(null)");

    {
        char list_copy[4096] = {};
        strncpy(list_copy, bcast_list ? bcast_list : "127.0.0.1", sizeof(list_copy) - 1);

        struct sockaddr_in dest;
        memset(&dest, 0, sizeof(dest));
        dest.sin_family = AF_INET;
        dest.sin_port = htons((unsigned short)port);

        char* line = list_copy;
        char* list_end = list_copy + sizeof(list_copy) - 1;
        while (line >= list_copy && line < list_end && *line) {
            char* nl = strchr(line, '\n');
            if (nl) *nl = '\0';
            if (line[0] != '\0') {
                inet_pton(AF_INET, line, &dest.sin_addr);
                int sent = sendto(sock, request, (int)strlen(request), 0, (struct sockaddr*)&dest, sizeof(dest));
                if (sent == SOCKET_ERROR) {
                    LOGF("[Discovery] sendto to %s failed: %lu", line, (unsigned long)WSAGetLastError());
                }
            }
            if (nl && nl < list_end) line = nl + 1; else break;
        }
    }

    LOGF("[Discovery] Waiting %d ms for responses...", timeout_ms);

    int count = 0;
    char* out_pos = out;
    size_t remaining = out_size - 1;

    const ULONGLONG deadline = GetTickCount64() + rcv_timeout;
    while (count < DISCOVERY_MAX_SERVERS) {
        const ULONGLONG now = GetTickCount64();
        if (now >= deadline) break;
        DWORD remaining_ms = static_cast<DWORD>(deadline - now);
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&remaining_ms, sizeof(remaining_ms));
        struct sockaddr_in from;
        int from_len = sizeof(from);
        char buf[DISCOVERY_BUF_SIZE] = {};
        int n = recvfrom(sock, buf, sizeof(buf) - 1, 0, (struct sockaddr*)&from, &from_len);
        if (n == SOCKET_ERROR) {
            int err = WSAGetLastError();
            if (err == WSAETIMEDOUT) break;
            if (err == WSAECONNRESET) continue;
            LOGF("[Discovery] recvfrom error: %d", err);
            break;
        }
        if (n <= 0) break;

        buf[n] = '\0';

        char* name = strchr(buf, '\n');
        if (!name) continue;
        *name++ = '\0';
        if (strcmp(buf, DISCOVERY_RESPONSE_MAGIC) != 0) continue;
        char* advertised_ip = strchr(name, '\n');
        if (!advertised_ip) continue;
        *advertised_ip++ = '\0';
        if (!*name || strpbrk(name, "|\r")) continue;
        char* port = strchr(advertised_ip, '\n');
        if (!port) continue;
        ++port;
        port[strcspn(port, "\n")] = '\0';
        if (!*port || strlen(port) > 5 || port[strspn(port, "0123456789")] ||
            atoi(port) < 1 || atoi(port) > 65535) continue;
        char ip[INET_ADDRSTRLEN];
        if (!inet_ntop(AF_INET, &from.sin_addr, ip, sizeof(ip))) continue;

        // Dedup by IP (temp compare, no in-place buffer modification)
        int dup = 0;
        char* check = out;
        char* out_end = out_pos;
        while (check && check < out_end) {
            char* first_pipe = strchr(check, '|');
            if (first_pipe) {
                char* ip_start = first_pipe + 1;
                char* ip_end = strchr(ip_start, '|');
                char* nl = strchr(ip_start, '\n');
                char* term = NULL;
                if (ip_end && (!nl || ip_end < nl))
                    term = ip_end;
                else if (nl)
                    term = nl;

                if (term) {
                    size_t ip_len = term - ip_start;
                    if (ip_len < 64 && ip_len == strlen(ip) && memcmp(ip_start, ip, ip_len) == 0) {
                        dup = 1;
                        break;
                    }
                }
            }

            char* next_nl = strchr(check, '\n');
            check = next_nl ? next_nl + 1 : NULL;
        }
        if (dup) continue;

        int written = snprintf(out_pos, remaining, "%s|%s|%s\n", name, ip, port);
        if (written > 0 && written < (int)remaining) {
            out_pos += written;
            remaining -= written;
            count++;
        } else {
            break;
        }
    }

    LOGF("[Discovery] UDP done: %d servers found", count);
    if (count > 0) LOGF("[Discovery] First response: %s", out);

    closesocket(sock);
    WSACleanup();
    return count;
}
