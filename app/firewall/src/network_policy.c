/** @file network_policy.c
 * @brief Adapter-aware bootstrap and managed service socket checks.
 */
#include "../include/network_policy.h"
#include "worker_identity.h"
#include <stdlib.h>
#include <string.h>

/** @brief Return a host-order IPv4 address, or zero when absent. */
static uint32_t ipv4(SOCKET_ADDRESS addr) {
    if (!addr.lpSockaddr || addr.lpSockaddr->sa_family != AF_INET) {
        return 0;
    }
    return ntohl(((struct sockaddr_in*)addr.lpSockaddr)->sin_addr.s_addr);
}

/** @brief Only the supervised proxy worker owns upstream sockets. */
static DWORD network_pid(const wchar_t* name) {
    return !wcscmp(name, L"BigBrother Web Proxy") ? bb_network_worker(name) : bb_service_pid(name);
}

/** @brief Keep the service process object alive while its PID is used to classify sockets. */
static void refresh_service(ServiceIdentity* identity, const wchar_t* name) {
    DWORD pid = name ? network_pid(name) : 0;
    if (identity->process && identity->pid == pid &&
        WaitForSingleObject(identity->process, 0) == WAIT_TIMEOUT) {
        return;
    }
    if (identity->process) {
        CloseHandle(identity->process);
    }
    *identity = (ServiceIdentity){0};
    HANDLE process = pid ? OpenProcess(SYNCHRONIZE, FALSE, pid) : NULL;
    if (process && network_pid(name) == pid) {
        identity->pid = pid;
        identity->process = process;
    } else if (process) {
        CloseHandle(process);
    }
}

void NetworkPolicyClose(NetworkPolicy* policy) {
    refresh_service(&policy->backend, NULL);
    refresh_service(&policy->server_service, NULL);
    refresh_service(&policy->proxy, NULL);
    free(policy->adapters);
    policy->adapters = NULL;
}

void NetworkPolicyRefresh(NetworkPolicy* policy, const char* path) {
    ULONGLONG now = GetTickCount64();
    if (now < policy->refresh_at) {
        return;
    }
    policy->refresh_at = now + 3000;

    DWORD enabled = 0, bytes_read = sizeof(enabled);
    LONG result_code = RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\BigBrother\\WebProxy", L"Enabled",
                                    RRF_SUBKEY_WOW6464KEY | RRF_RT_REG_DWORD, NULL, &enabled, &bytes_read);
    policy->managed_web = result_code == ERROR_SUCCESS
                              ? enabled != 0
                              : result_code != ERROR_FILE_NOT_FOUND && result_code != ERROR_PATH_NOT_FOUND;
    refresh_service(&policy->backend, L"BigBrother Client");
    refresh_service(&policy->server_service, L"BigBrother Server");
    refresh_service(&policy->proxy, policy->managed_web ? L"BigBrother Web Proxy" : NULL);
    char host[64] = {0};
    struct in_addr ip = {0};
    GetPrivateProfileStringA("server", "address", "", host, sizeof(host), path);
    if (!strcmp(host, ".")) {
        strcpy(host, "127.0.0.1");
    }
    policy->server = inet_pton(AF_INET, host, &ip) == 1 ? ntohl(ip.s_addr) : 0;
    policy->server_port = GetPrivateProfileIntA("server", "port", 1984, path);
    if (!policy->server_port || policy->server_port > 65535) {
        policy->server_port = 1984;
    }

    ULONG bytes = 15000;
    IP_ADAPTER_ADDRESSES* next = NULL;
    ULONG result = ERROR_BUFFER_OVERFLOW;
    for (int attempt = 0; result == ERROR_BUFFER_OVERFLOW && attempt < 3; ++attempt) {
        free(next);
        next = malloc(bytes);
        if (!next) {
            break;
        }
        result = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST, NULL, next,
                                      &bytes);
    }
    free(policy->adapters);
    policy->adapters = result == NO_ERROR ? next : NULL;
    if (result != NO_ERROR) {
        free(next);
    }
}

bool NetworkResolver(const NetworkPolicy* policy, ULONG iface, uint32_t ip) {
    if (!ip) {
        return false;
    }
    for (const IP_ADAPTER_ADDRESSES* adapter = policy->adapters; adapter; adapter = adapter->Next) {
        if (adapter->OperStatus != IfOperStatusUp) {
            continue;
        }
        // Windows delivers traffic to a configured local DNS stub over loopback.
        if (adapter->IfIndex != iface && (ip >> 24) != 127) {
            continue;
        }
        for (const IP_ADAPTER_DNS_SERVER_ADDRESS* server = adapter->FirstDnsServerAddress; server;
             server = server->Next) {
            if (ipv4(server->Address) == ip) {
                return true;
            }
        }
    }
    return false;
}

bool NetworkResolver6(const NetworkPolicy* policy, ULONG iface, const void* ip) {
    IN6_ADDR address;
    memcpy(&address, ip, sizeof(address));
    if (IN6_IS_ADDR_UNSPECIFIED(&address) || IN6_IS_ADDR_MULTICAST(&address)) return false;
    for (const IP_ADAPTER_ADDRESSES* a = policy->adapters; a; a = a->Next) {
        if (a->OperStatus != IfOperStatusUp ||
            (a->Ipv6IfIndex != iface && !IN6_IS_ADDR_LOOPBACK(&address))) continue;
        for (const IP_ADAPTER_DNS_SERVER_ADDRESS* server = a->FirstDnsServerAddress; server;
             server = server->Next) {
            const SOCKADDR_IN6* sa = (const SOCKADDR_IN6*)server->Address.lpSockaddr;
            if (sa && server->Address.iSockaddrLength >= (int)sizeof(*sa) && sa->sin6_family == AF_INET6 &&
                (!sa->sin6_scope_id || sa->sin6_scope_id == iface) &&
                IN6_ADDR_EQUAL(&sa->sin6_addr, &address)) return true;
        }
    }
    return false;
}

/** @brief Match an outbound discovery reply to the local server's unique UDP endpoint. */
static bool discovery_server(const ServiceIdentity* service, uint32_t src) {
    if (!service->process || WaitForSingleObject(service->process, 0) != WAIT_TIMEOUT) {
        return false;
    }
    DWORD size = 0;
    if (GetExtendedUdpTable(NULL, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0) !=
        ERROR_INSUFFICIENT_BUFFER) {
        return false;
    }
    MIB_UDPTABLE_OWNER_PID* table = malloc(size);
    bool found = false;
    if (table && GetExtendedUdpTable(table, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0) == NO_ERROR) {
        for (DWORD i = 0; i < table->dwNumEntries; ++i) {
            const MIB_UDPROW_OWNER_PID* row = &table->table[i];
            if (ntohs((u_short)row->dwLocalPort) != 42069 ||
                (row->dwLocalAddr && ntohl(row->dwLocalAddr) != src)) {
                continue;
            }
            if (row->dwOwningPid != service->pid) {
                found = false;
                break;
            }
            found = true;
        }
    }
    free(table);
    return found;
}

bool NetworkBootstrap(const NetworkPolicy* policy, ULONG iface, bool loopback, uint32_t src, uint32_t dst,
                      bool tcp, unsigned source_port, unsigned dest_port, const void* payload,
                      size_t length) {
    if (tcp) {
        return policy->server && ((dst == policy->server && dest_port == policy->server_port) ||
                                  (loopback && src == policy->server && source_port == policy->server_port));
    }
    bool dhcp = source_port == 68 && dest_port == 67;
    const char request[] = "BIGBROTHER_DISCOVERY\n1\n";
    bool discover = source_port == 42068 && dest_port == 42069 && length == sizeof(request) - 1 &&
                    !memcmp(payload, request, length);
    const char reply[] = "BIGBROTHER_DISCOVERY_RESPONSE\n";
    bool reply_to_lan = source_port == 42069 && dest_port == 42068 && length > sizeof(reply) - 1 &&
                        !memcmp(payload, reply, sizeof(reply) - 1) &&
                        discovery_server(&policy->server_service, src);
    if (loopback && (discover || reply_to_lan)) {
        return true;
    }
    if (!dhcp && !discover && !reply_to_lan) {
        return false;
    }
    if (dst == UINT32_MAX && (dhcp || discover)) {
        return true;
    }
    for (const IP_ADAPTER_ADDRESSES* adapter = policy->adapters; adapter; adapter = adapter->Next) {
        if (adapter->IfIndex != iface || adapter->OperStatus != IfOperStatusUp) {
            continue;
        }
        if (dhcp && dst && dst == ipv4(adapter->Dhcpv4Server)) {
            return true;
        }
        for (const IP_ADAPTER_UNICAST_ADDRESS* address = adapter->FirstUnicastAddress; address;
             address = address->Next) {
            uint32_t ip = ipv4(address->Address);
            unsigned bits = address->OnLinkPrefixLength;
            if (!ip || !bits || bits > 32) {
                continue;
            }
            uint32_t mask = UINT32_MAX << (32 - bits);
            if (discover && bits < 31 && dst == (ip | ~mask)) {
                return true;
            }
            if (reply_to_lan && (dst & mask) == (ip & mask)) {
                return true;
            }
        }
    }
    return false;
}

/** @brief Locate the bounded ownership slot for a TCP tuple. */
static SocketOwner* flow_slot(NetworkPolicy* policy, uint32_t src, uint32_t dst, unsigned sport,
                              unsigned dport) {
    uint32_t hash = ((src * 31 + dst) * 31 + sport) * 31 + dport;
    return &policy->trusted[hash % (sizeof(policy->trusted) / sizeof(policy->trusted[0]))];
}

void NetworkNewFlow(NetworkPolicy* policy, uint32_t src, uint32_t dst, unsigned sport, unsigned dport) {
    flow_slot(policy, src, dst, sport, dport)->until = 0;
    flow_slot(policy, dst, src, dport, sport)->until = 0;
}

/** @brief Snapshot the requested Windows TCP table, retrying when its size changes. */
static void* tcp_table(ULONG family, TCP_TABLE_CLASS type) {
    DWORD bytes = 0;
    void* table = NULL;
    for (unsigned attempt = 0; attempt < 3; ++attempt) {
        DWORD rc = GetExtendedTcpTable(table, &bytes, FALSE, family, type, 0);
        if (rc == NO_ERROR) {
            return table;
        }
        free(table);
        if (rc != ERROR_INSUFFICIENT_BUFFER || !(table = malloc(bytes))) {
            return NULL;
        }
    }
    free(table);
    return NULL;
}

bool NetworkServiceListening(const ServiceIdentity* service, uint32_t ip, unsigned port, bool allow_wildcard) {
    if (!service->process || WaitForSingleObject(service->process, 0) != WAIT_TIMEOUT) {
        return false;
    }
    MIB_TCPTABLE_OWNER_PID* table = tcp_table(AF_INET, TCP_TABLE_OWNER_PID_LISTENER);
    bool found = false;
    for (DWORD i = 0; table && i < table->dwNumEntries; ++i) {
        const MIB_TCPROW_OWNER_PID* row = &table->table[i];
        if (ntohs((u_short)row->dwLocalPort) != port ||
            (row->dwLocalAddr && ntohl(row->dwLocalAddr) != ip)) {
            continue;
        }
        if (row->dwOwningPid != service->pid || (!row->dwLocalAddr && !allow_wildcard)) {
            found = false;
            break;
        }
        found = true;
    }
    free(table);
    return found;
}

bool NetworkLocalSocketPair(bool ipv6, unsigned port, unsigned peer, bool handshake) {
    if (!port || !peer || port == peer) return false;
    void* table = tcp_table(ipv6 ? AF_INET6 : AF_INET, TCP_TABLE_OWNER_PID_ALL);
    if (!table) return false;
    DWORD local_pid = 0, peer_pid = 0, listener_pid = 0;
    bool unique_listener = true;
    const MIB_TCP6TABLE_OWNER_PID* v6 = table;
    const MIB_TCPTABLE_OWNER_PID* v4 = table;
    const DWORD loopback = htonl(INADDR_LOOPBACK);
    const IN6_ADDR loopback6 = IN6ADDR_LOOPBACK_INIT, any6 = IN6ADDR_ANY_INIT;
    DWORD count = ipv6 ? v6->dwNumEntries : v4->dwNumEntries;
    for (DWORD i = 0; i < count; ++i) {
        bool local, remote, wildcard;
        DWORD state, pid;
        unsigned local_port, remote_port;
        if (ipv6) {
            const MIB_TCP6ROW_OWNER_PID* row = &v6->table[i];
            local = !memcmp(row->ucLocalAddr, &loopback6, sizeof(loopback6));
            remote = !memcmp(row->ucRemoteAddr, &loopback6, sizeof(loopback6));
            wildcard = !memcmp(row->ucLocalAddr, &any6, sizeof(any6));
            state = row->dwState;
            pid = row->dwOwningPid;
            local_port = ntohs((u_short)row->dwLocalPort);
            remote_port = ntohs((u_short)row->dwRemotePort);
        } else {
            const MIB_TCPROW_OWNER_PID* row = &v4->table[i];
            local = row->dwLocalAddr == loopback;
            remote = row->dwRemoteAddr == loopback;
            wildcard = !row->dwLocalAddr;
            state = row->dwState;
            pid = row->dwOwningPid;
            local_port = ntohs((u_short)row->dwLocalPort);
            remote_port = ntohs((u_short)row->dwRemotePort);
        }
        if (handshake && state == MIB_TCP_STATE_LISTEN && local_port == peer && (wildcard || local)) {
            if (wildcard || !pid || (listener_pid && listener_pid != pid)) unique_listener = false;
            listener_pid = pid;
        }
        if (!local || !remote || state < MIB_TCP_STATE_SYN_SENT ||
            state > (handshake ? MIB_TCP_STATE_ESTAB : MIB_TCP_STATE_LAST_ACK)) continue;
        DWORD* owner;
        if (local_port == port && remote_port == peer) owner = &local_pid;
        else if (local_port == peer && remote_port == port) owner = &peer_pid;
        else continue;
        if (!pid || (*owner && *owner != pid)) {
            free(table);
            return false;
        }
        *owner = pid;
    }
    free(table);
    if (handshake && (!unique_listener || (listener_pid && listener_pid != local_pid))) return false;
    if (!peer_pid && handshake) peer_pid = listener_pid;
    return local_pid && local_pid == peer_pid;
}

DWORD NetworkTcpOwner(uint32_t src, uint32_t dst, unsigned sport, unsigned dport) {
    MIB_TCPTABLE_OWNER_PID* table = tcp_table(AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS);
    DWORD pid = 0;
    for (DWORD i = 0; table && i < table->dwNumEntries; ++i) {
        const MIB_TCPROW_OWNER_PID* row = &table->table[i];
        if (row->dwState < MIB_TCP_STATE_SYN_SENT || row->dwState > MIB_TCP_STATE_LAST_ACK ||
            ntohl(row->dwLocalAddr) != src || ntohl(row->dwRemoteAddr) != dst ||
            ntohs((u_short)row->dwLocalPort) != sport || ntohs((u_short)row->dwRemotePort) != dport) {
            continue;
        }
        if (!row->dwOwningPid || (pid && pid != row->dwOwningPid)) {
            pid = 0;
            break;
        }
        pid = row->dwOwningPid;
    }
    free(table);
    return pid;
}

DWORD NetworkTcpOwner6(const void* src, const void* dst, unsigned sport, unsigned dport) {
    // A loopback pair can carry a nonzero scope ID but never spans interfaces.
    const IN6_ADDR loopback = IN6ADDR_LOOPBACK_INIT;
    bool local = !memcmp(src, &loopback, sizeof(loopback)) && !memcmp(dst, &loopback, sizeof(loopback));
    MIB_TCP6TABLE_OWNER_PID* table = tcp_table(AF_INET6, TCP_TABLE_OWNER_PID_CONNECTIONS);
    DWORD pid = 0;
    for (DWORD i = 0; table && i < table->dwNumEntries; ++i) {
        const MIB_TCP6ROW_OWNER_PID* row = &table->table[i];
        if (row->dwState < MIB_TCP_STATE_SYN_SENT || row->dwState > MIB_TCP_STATE_LAST_ACK ||
            ntohs((u_short)row->dwLocalPort) != sport || ntohs((u_short)row->dwRemotePort) != dport ||
            memcmp(row->ucLocalAddr, src, sizeof(row->ucLocalAddr)) ||
            memcmp(row->ucRemoteAddr, dst, sizeof(row->ucRemoteAddr))) {
            continue;
        }
        if ((!local && (row->dwLocalScopeId || row->dwRemoteScopeId)) || !row->dwOwningPid ||
            (pid && pid != row->dwOwningPid)) {
            pid = 0;
            break;
        }
        pid = row->dwOwningPid;
    }
    free(table);
    return pid;
}

bool NetworkServiceFlow(NetworkPolicy* policy, uint32_t src, uint32_t dst, unsigned sport, unsigned dport,
                        const ServiceIdentity* service, bool closing) {
    if (!service->process || WaitForSingleObject(service->process, 0) != WAIT_TIMEOUT) {
        return false;
    }
    SocketOwner* cached = flow_slot(policy, src, dst, sport, dport);
    ULONGLONG now = GetTickCount64();
    if (cached->until > now && cached->src == src && cached->dst == dst && cached->sport == sport &&
        cached->dport == dport) {
        if (closing) {
            cached->until = now + 2000;
        }
        return cached->pid == service->pid;
    }
    MIB_TCPTABLE_OWNER_PID* table = tcp_table(AF_INET, TCP_TABLE_OWNER_PID_ALL);
    DWORD pid = 0;
    if (table) {
        for (DWORD i = 0; i < table->dwNumEntries; ++i) {
            const MIB_TCPROW_OWNER_PID* row = &table->table[i];
            if (ntohl(row->dwLocalAddr) == src && ntohl(row->dwRemoteAddr) == dst &&
                ntohs((u_short)row->dwLocalPort) == sport && ntohs((u_short)row->dwRemotePort) == dport) {
                pid = row->dwOwningPid;
                break;
            }
        }
    }
    free(table);
    if (pid) {
        *cached = (SocketOwner){
            src, dst, (unsigned short)sport, (unsigned short)dport, pid, now + (closing ? 2000 : 30000)};
    }
    return pid == service->pid;
}
