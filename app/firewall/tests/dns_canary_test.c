#include <assert.h>
#include <winsock2.h>
#include <windows.h>
#include <windivert.h>
#include <windns.h>
#include "../include/network_policy.h"
#include "../include/firewall.h"

// Run the packet loop with real packet helpers and no WinDivert driver.
static HANDLE test_open(const char*, WINDIVERT_LAYER, INT16, UINT64);
static BOOL test_set_param(HANDLE, WINDIVERT_PARAM, UINT64);
static BOOL test_recv(HANDLE, VOID*, UINT, UINT*, UINT64,
                      WINDIVERT_ADDRESS*, UINT*, LPOVERLAPPED);
static BOOL test_send(HANDLE, const VOID*, UINT, UINT*, const WINDIVERT_ADDRESS*);
static BOOL test_close(HANDLE);

static bool test_resolver(const NetworkPolicy *policy, ULONG iface, uint32_t ip) {
    (void)policy;
    return iface == 7 && ip == 0x08080808;
}
static bool test_resolver6(const NetworkPolicy* ignored, ULONG iface, const void* ip) {
    (void)ignored;
    SOCKADDR_IN6 resolver = {.sin6_family = AF_INET6, .sin6_scope_id = 7};
    resolver.sin6_addr.s6_addr[0] = 0xfd;
    resolver.sin6_addr.s6_addr[15] = 2;
    IP_ADAPTER_DNS_SERVER_ADDRESS server = {.Address = {(SOCKADDR*)&resolver, sizeof(resolver)}};
    IP_ADAPTER_ADDRESSES adapter = {.Ipv6IfIndex = 7, .OperStatus = IfOperStatusUp,
                                    .FirstDnsServerAddress = &server};
    NetworkPolicy policy = {.adapters = &adapter};
    return NetworkResolver6(&policy, iface, ip);
}
static PDNS_RECORD warm_records;
static unsigned cache_reads, resolver_reads;
static bool cold_cache;
static DNS_STATUS test_query(PCSTR name, WORD type, DWORD options, PIP4_ARRAY servers, PDNS_RECORD *records,
                             PVOID *reserved) {
    (void)servers;
    (void)reserved;
    assert(!strcmp(name, "example.com"));
    assert(type == DNS_TYPE_A || (type == DNS_TYPE_AAAA && !g_BlockIpv6));
    if (options & DNS_QUERY_NO_WIRE_QUERY) {
        ++cache_reads;
        if (cold_cache) return DNS_ERROR_RECORD_DOES_NOT_EXIST;
    } else {
        assert((options & DNS_QUERY_TREAT_AS_FQDN) && (options & DNS_QUERY_NO_MULTICAST) &&
               (options & DNS_QUERY_NO_NETBT));
        ++resolver_reads;
    }
    *records = warm_records;
    return ERROR_SUCCESS;
}
static void test_free_records(PDNS_RECORD records, DNS_FREE_TYPE type) {
    assert(records == warm_records && type == DnsFreeRecordList);
}
#define DnsQuery_A test_query
#undef DnsRecordListFree
#define DnsRecordListFree test_free_records
#define NetworkResolver test_resolver
#define NetworkResolver6 test_resolver6
#define WinDivertOpen test_open
#define WinDivertSetParam test_set_param
#define WinDivertRecvEx test_recv
#define WinDivertSend test_send
#define WinDivertClose test_close
#define main firewall_main
#include "../src/firewall.c"
#undef main

static unsigned char input[512], output[512];
static UINT input_len, output_len;
static WINDIVERT_ADDRESS input_addr, output_addr;
static int send_count, fail_send, fail_open, fail_setup;

static HANDLE test_open(const char* filter, WINDIVERT_LAYER layer, INT16 priority, UINT64 flags) {
    (void)filter; (void)layer; (void)priority; (void)flags;
    return fail_open ? INVALID_HANDLE_VALUE : (HANDLE)1;
}

static BOOL test_set_param(HANDLE handle, WINDIVERT_PARAM param, UINT64 value) {
    (void)handle; (void)param; (void)value;
    return !fail_setup;
}

static BOOL test_recv(HANDLE handle, VOID* packet, UINT capacity, UINT* received,
                      UINT64 flags, WINDIVERT_ADDRESS* addr, UINT* addr_len,
                      LPOVERLAPPED overlapped) {
    (void)handle; (void)flags; (void)addr_len; (void)overlapped;
    assert(capacity >= input_len);
    memcpy(packet, input, input_len);
    *received = input_len;
    *addr = input_addr;
    assert(SetEvent(g_ServiceStopEvent));
    return TRUE;
}

static BOOL test_send(HANDLE handle, const VOID* packet, UINT len, UINT* sent,
                      const WINDIVERT_ADDRESS* addr) {
    (void)handle; (void)sent;
    assert(len <= sizeof(output));
    send_count++;
    memcpy(output, packet, len);
    output_len = len;
    output_addr = *addr;
    if (fail_send) SetLastError(ERROR_ACCESS_DENIED);
    return !fail_send;
}

static BOOL test_close(HANDLE handle) {
    (void)handle;
    return TRUE;
}

static UINT make_query(uint16_t type, uint16_t flags, int edns) {
    memset(input, 0, sizeof(input));
    WINDIVERT_IPHDR* ip = (WINDIVERT_IPHDR*)input;
    ip->Version = 4;
    ip->HdrLength = 5;
    ip->TTL = 64;
    ip->Protocol = IPPROTO_UDP;
    ip->SrcAddr = htonl(0xC0A80164);
    ip->DstAddr = htonl(0x08080808);
    WINDIVERT_UDPHDR* udp = (WINDIVERT_UDPHDR*)(ip + 1);
    udp->SrcPort = htons(53001);
    udp->DstPort = htons(53);
    uint8_t* data = (uint8_t*)(udp + 1);
    DnsHeader* dns = (DnsHeader*)data;
    dns->transaction_id = htons(0xABCD);
    dns->flags = htons(flags);
    dns->question_count = htons(1);
    const char name[] = "\x13" "UsE-Application-DNS" "\x03" "NET";
    memcpy(data + sizeof(*dns), name, sizeof(name));
    UINT question_end = sizeof(*dns) + sizeof(name);
    data[question_end++] = (uint8_t)(type >> 8);
    data[question_end++] = (uint8_t)type;
    data[question_end++] = 0;
    data[question_end++] = 1;
    UINT dns_len = question_end;
    if (edns) {
        const uint8_t opt[] = {0, 0, 41, 0x10, 0, 0, 0, 0x80, 0, 0, 0};
        memcpy(data + dns_len, opt, sizeof(opt));
        dns_len += sizeof(opt);
        dns->additional_count = htons(1);
    }
    udp->Length = htons(sizeof(*udp) + dns_len);
    input_len = sizeof(*ip) + sizeof(*udp) + dns_len;
    ip->Length = htons(input_len);
    memset(&input_addr, 0, sizeof(input_addr));
    input_addr.Outbound = 1;
    input_addr.Network.IfIdx = 7;
    input_addr.Network.SubIfIdx = 2;
    assert(WinDivertHelperCalcChecksums(input, input_len, &input_addr, 0));
    g_FiltrationEnabled = 1;
    fail_send = 0;
    return sizeof(*ip) + sizeof(*udp) + question_end;
}

static void run_packet(void) {
    send_count = 0;
    output_len = 0;
    assert(WinDivertHelperCalcChecksums(input, input_len, &input_addr, 0));
    g_ServiceStopEvent = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(g_ServiceStopEvent);
    HANDLE ready = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(ready);
    assert(FirewallServiceThread(ready) == STATUS_OK);
    assert(WaitForSingleObject(ready, 0) == WAIT_OBJECT_0);
    CloseHandle(ready);
    CloseHandle(g_ServiceStopEvent);
}

static void assert_passthrough(void) {
    run_packet();
    assert(send_count == 1);
    assert(output_len == input_len);
    assert(memcmp(input, output, input_len) == 0);
    assert(memcmp(&input_addr, &output_addr, sizeof(input_addr)) == 0);
}

static void check_response(uint16_t type, uint16_t query_flags, int edns, int fail) {
    UINT expected_len = make_query(type, query_flags, edns);
    fail_send = fail;
    run_packet();
    assert(send_count == 1);
    assert(output_len == expected_len);
    assert(!output_addr.Outbound);
    assert(output_addr.Network.IfIdx == input_addr.Network.IfIdx);
    assert(output_addr.Network.SubIfIdx == input_addr.Network.SubIfIdx);
    assert(output_addr.IPChecksum && output_addr.UDPChecksum);

    WINDIVERT_IPHDR* ip = (WINDIVERT_IPHDR*)output;
    WINDIVERT_IPHDR* original_ip = (WINDIVERT_IPHDR*)input;
    WINDIVERT_UDPHDR* udp = (WINDIVERT_UDPHDR*)(ip + 1);
    WINDIVERT_UDPHDR* original_udp = (WINDIVERT_UDPHDR*)(original_ip + 1);
    uint8_t* data = (uint8_t*)(udp + 1);
    DnsHeader* dns = (DnsHeader*)data;
    assert(ip->SrcAddr == original_ip->DstAddr && ip->DstAddr == original_ip->SrcAddr);
    assert(udp->SrcPort == original_udp->DstPort && udp->DstPort == original_udp->SrcPort);
    assert(ntohs(ip->Length) == output_len);
    assert(ntohs(udp->Length) == output_len - sizeof(*ip));
    assert(ntohs(dns->transaction_id) == 0xABCD);
    assert(ntohs(dns->flags) == (0x8083 | (query_flags & 0x0100)));
    assert(ntohs(dns->question_count) == 1);
    assert(!dns->answer_count && !dns->authority_count && !dns->additional_count);
    UINT question_offset = sizeof(*ip) + sizeof(*udp) + sizeof(*dns);
    assert(memcmp(input + question_offset, output + question_offset,
                  output_len - question_offset) == 0);
    unsigned char recalculated[512];
    memcpy(recalculated, output, output_len);
    assert(WinDivertHelperCalcChecksums(recalculated, output_len, NULL, 0));
    assert(memcmp(recalculated, output, output_len) == 0);
    DnsPacket parsed = DnsParse(data, ntohs(udp->Length) - sizeof(*udp));
    assert(parsed.is_valid && parsed.is_response && !parsed.answer_count);
    assert(strcmp(parsed.question.domain, "use-application-dns.net") == 0);
    assert(parsed.question.type == type && parsed.question.qclass == 1);
}

static WINDIVERT_IPV6HDR* make_query6(void) {
    make_query(28, 0x0100, 1);
    WINDIVERT_IPV6HDR* ip = (WINDIVERT_IPV6HDR*)input;
    size_t size = input_len - sizeof(WINDIVERT_IPHDR);
    memmove(ip + 1, input + sizeof(WINDIVERT_IPHDR), size);
    memset(ip, 0, sizeof(*ip));
    ip->Version = 6;
    ip->Length = htons(size);
    ip->NextHdr = IPPROTO_UDP;
    ip->HopLimit = 64;
    ((uint8_t*)ip->SrcAddr)[0] = ((uint8_t*)ip->DstAddr)[0] = 0xfd;
    ((uint8_t*)ip->SrcAddr)[15] = 1;
    ((uint8_t*)ip->DstAddr)[15] = 2;
    input_len = sizeof(*ip) + size;
    input_addr.IPv6 = 1;
    return ip;
}

static void link_local_tests(void) {
    WINDIVERT_IPV6HDR ip = {.NextHdr = IPPROTO_ICMPV6, .HopLimit = 255};
    struct {
        WINDIVERT_ICMPV6HDR header;
        uint8_t target[16];
    } ns = {.header = {.Type = 135}, .target = {0xfd, [15] = 2}};
    const uint8_t group[16] = {0xff, 2, [11] = 1, 0xff, 0, 0, 2};
    memcpy(ip.DstAddr, group, 16);
    assert(link_control6(&ip, &ns.header, 0, 0, 16));
    ns.target[15] = 3;
    assert(!link_control6(&ip, &ns.header, 0, 0, 16));
    ns.target[15] = 2;
    ip.HopLimit = 64;
    assert(!link_control6(&ip, &ns.header, 0, 0, 16));
    ip.HopLimit = 255;
    ns.header.Type = 128;
    assert(!link_control6(&ip, &ns.header, 0, 0, 16));
    ip.NextHdr = IPPROTO_UDP;
    assert(!link_control6(&ip, NULL, 546, 547, 4));
    memcpy(ip.DstAddr, (uint8_t[16]){0xff, 2, [13] = 1, [15] = 2}, 16);
    assert(link_control6(&ip, NULL, 546, 547, 4));
    assert(!link_control6(&ip, NULL, 546, 548, 4));
}

static void ipv6_packets(void) {
    link_local_tests();
    WINDIVERT_IPV6HDR* ip = make_query6();
    g_BlockIpv6 = 1;
    run_packet();
    assert(!send_count);
    g_FiltrationEnabled = 0;
    assert_passthrough();
    g_FiltrationEnabled = 1;
    g_BlockIpv6 = 0;
    for (int refused = 0; refused <= 1; ++refused) {
        if (refused) input[61] = 'X';
        run_packet();
        const WINDIVERT_IPV6HDR* reply = (const WINDIVERT_IPV6HDR*)output;
        assert(send_count == 1 && output_addr.IPv6 && !output_addr.Outbound && output_addr.UDPChecksum);
        assert(ntohs(reply->Length) == output_len - sizeof(*ip));
        assert(!memcmp(reply->SrcAddr, ip->DstAddr, 16) && !memcmp(reply->DstAddr, ip->SrcAddr, 16));
        DnsPacket dns = DnsParse(output + 48, output_len - 48);
        assert(dns.is_valid && dns.header.flags == (refused ? 0x8185 : 0x8183));
        uint8_t copy[512];
        memcpy(copy, output, output_len);
        assert(WinDivertHelperCalcChecksums(copy, output_len, NULL, 0));
        assert(!memcmp(copy, output, output_len));
    }
    input[61] = 'A';
    assert_passthrough();
    input_addr.Network.IfIdx = 8;
    run_packet();
    assert(!send_count);
    ((WINDIVERT_UDPHDR*)(ip + 1))->DstPort = htons(8080);
    run_packet();
    assert(!send_count);
    assert(!WhitelistAdd(&g_Whitelist, "[fd00::2]:8080"));
    assert_passthrough();
    assert(!WhitelistAdd(&g_Blacklist, "[fd00::2]:8080"));
    run_packet();
    assert(!send_count);
    g_BlockIpv6 = 1;
}

static void ipv6_answers(void) {
    const uint8_t answer[] = {
        0,1, 0x81,0x80, 0,1, 0,3, 0,0, 0,0,
        1,'a',3,'n','e','t',0, 0,28,0,1,
        0xc0,12, 0,5,0,1, 0,0,0,30, 0,4, 1,'b',0xc0,14,
        1,'b',0xc0,14, 0,28,0,1, 0,0,0,60, 0,16, 0xfd,0,0,0,0,0,0,0,0,0,0,0,0,0,0,2,
        1,'c',0xc0,14, 0,28,0,1, 0,0,0,60, 0,16, 0xfd,0,0,0,0,0,0,0,0,0,0,0,0,0,0,3
    };
    DnsPacket dns = DnsParse(answer, sizeof(answer));
    assert(dns.is_valid && dns.answer_count == 1 && dns.answers[0].ttl == 30);
    assert(!DnsParse(answer, sizeof(answer) - 1).is_valid);
    IpAddress server = Ip6((uint8_t[16]){0xfd, [15] = 2});
    IpAddress client = Ip6((uint8_t[16]){0xfd, [15] = 1});
    assert(IpEqual(dns.answers[0].ip, server));
    static PendingDns pending[512];
    DnsConnection conn = {pending, {client, server, 7, 50000, 53}, false};
    uint8_t query[23];
    memcpy(query, answer, sizeof(query));
    query[2] = 1;
    query[3] = query[7] = 0;
    assert(allowed_dns_frame(query, sizeof(query), &conn));
    conn.response = true;
    conn.client.dst.bytes[8] = 1;
    assert(!allowed_dns_frame(answer, sizeof(answer), &conn));
    conn.client.dst = server;
    assert(allowed_dns_frame(answer, sizeof(answer), &conn));
    WebDestination dest = {server, 443, time(NULL), false};
    assert(allowed_web_name("a.net", true, &dest));
    assert(!allowed_web_name("b.net", true, &dest));
    dest.ip.bytes[15] = 3;
    assert(!allowed_web_name("a.net", false, &dest));
    dest.ip = server;
    dest.now += 31;
    assert(!allowed_web_name("a.net", false, &dest));

    // An IPv4 resolver can return a usable AAAA record without granting its own address.
    IpAllowlistClear(&g_IpAllowlist);
    conn.client.src = Ip4(0xc0000201);
    conn.client.dst = Ip4(0xc0000202);
    conn.response = false;
    assert(allowed_dns_frame(query, sizeof(query), &conn));
    conn.response = true;
    assert(allowed_dns_frame(answer, sizeof(answer), &conn));
    assert(IpAllowlistContains(&g_IpAllowlist, server));
    assert(!IpAllowlistContains(&g_IpAllowlist, conn.client.dst));
}

static void direct_dns_test(void) {
    char folder[MAX_PATH], old_config[MAX_PATH];
    strcpy(old_config, g_ConfigPath);
    assert(GetTempPathA(sizeof(folder), folder));
    assert(GetTempFileNameA(folder, "bbd", 0, g_ConfigPath));
    assert(WritePrivateProfileStringA("filtration", "inspect_web_names", "1", g_ConfigPath));
    const char rules[] = "*.net:443\n!xse-application-dns.net:443\n";
    assert(!WhitelistLoadFromData(&g_Whitelist, &g_Blacklist, rules, strlen(rules)));
    for (int type = 1; type <= 65; type += 64) {
        UINT trimmed = make_query(type, 0x0100, 1);
        input[41] = 'X';
        run_packet();
        assert(send_count == 1 && !output_addr.Outbound && output_len == trimmed);
        DnsPacket reply = DnsParse(output + 28, output_len - 28);
        assert(reply.is_valid && reply.is_response && reply.header.flags == 0x8185);
        assert(!reply.header.answer_count && !reply.header.additional_count);
        assert(!strcmp(reply.question.domain, "xse-application-dns.net"));
        input[41] = 'A';
        assert_passthrough();
        input[41] = 'X';
        g_FiltrationEnabled = 0;
        assert_passthrough();
    }
    ipv6_packets();
    ipv6_answers();
    check_response(1, 0x0100, 1, 0);
    static PendingDns pending[512];
    DnsConnection conn = {pending, {Ip4(1), Ip4(2), 3, 50000, 53}, false};
    make_query(1, 0x0100, 0);
    input[41] = 'X';
    assert(!allowed_dns_frame(input + 28, input_len - 28, &conn));
    input[41] = 'A';
    assert(allowed_dns_frame(input + 28, input_len - 28, &conn));
    conn.response = true;
    input[30] = 0x81;
    input[31] = 0x80;
    input[35] = 1;
    const uint8_t record[] = {0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 3};
    memcpy(input + input_len, record, sizeof(record));
    assert(allowed_dns_frame(input + 28, input_len - 28 + sizeof(record), &conn));
    assert(!allowed_dns_frame(input + 28, input_len - 28 + sizeof(record), &conn));
    WebDestination dest = {Ip4(0xc0000203), 443, time(NULL), false};
    assert(allowed_web_name("ase-application-dns.net", true, &dest));
    assert(!allowed_web_name("bse-application-dns.net", true, &dest));
    dest.now += 61;
    assert(!allowed_web_name("ase-application-dns.net", true, &dest));
    WhitelistFree(&g_Whitelist);
    WhitelistFree(&g_Blacklist);
    IpAllowlistFree(&g_IpAllowlist);
    IpAllowlistFree(&g_IpBlocklist);
    assert(DeleteFileA(g_ConfigPath));
    strcpy(g_ConfigPath, old_config);
}

static int peer_process(bool ipv6, unsigned port) {
    WSADATA wsa;
    assert(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET client = socket(ipv6 ? AF_INET6 : AF_INET, SOCK_STREAM, IPPROTO_TCP);
    struct sockaddr_in addr = {.sin_family = AF_INET, .sin_port = htons((u_short)port),
                               .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    struct sockaddr_in6 addr6 = {.sin6_family = AF_INET6, .sin6_port = htons((u_short)port),
                                 .sin6_addr = IN6ADDR_LOOPBACK_INIT};
    DWORD timeout = 10000;
    assert(setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout)) == 0);
    assert(connect(client, ipv6 ? (const struct sockaddr*)&addr6 : (const struct sockaddr*)&addr,
                   ipv6 ? sizeof(addr6) : sizeof(addr)) == 0);
    char done;
    assert(recv(client, &done, 1, 0) == 1);
    closesocket(client);
    WSACleanup();
    return 0;
}

static void check_cross_process_pair(bool ipv6, SOCKET listener, unsigned port) {
    char exe[MAX_PATH], args[MAX_PATH + 32];
    assert(GetModuleFileNameA(NULL, exe, sizeof(exe)));
    snprintf(args, sizeof(args), "\"%s\" --peer %u %d", exe, port, ipv6);
    STARTUPINFOA startup = {.cb = sizeof(startup)};
    PROCESS_INFORMATION child;
    assert(CreateProcessA(exe, args, NULL, NULL, FALSE, 0, NULL, NULL, &startup, &child));
    fd_set readers;
    FD_ZERO(&readers);
    FD_SET(listener, &readers);
    struct timeval timeout = {10, 0};
    assert(select(0, &readers, NULL, NULL, &timeout) == 1);
    SOCKADDR_INET addr;
    int size = sizeof(addr);
    SOCKET conn = accept(listener, (struct sockaddr*)&addr, &size);
    assert(conn != INVALID_SOCKET);
    unsigned peer = ntohs(ipv6 ? addr.Ipv6.sin6_port : addr.Ipv4.sin_port);
    assert(!NetworkLocalSocketPair(ipv6, peer, port, true));
    assert(!NetworkLocalSocketPair(ipv6, peer, port, false));
    assert(!NetworkLocalSocketPair(ipv6, port, peer, false));
    assert(send(conn, "x", 1, 0) == 1);
    closesocket(conn);
    assert(WaitForSingleObject(child.hProcess, 10000) == WAIT_OBJECT_0);
    DWORD code;
    assert(GetExitCodeProcess(child.hProcess, &code) && code == 0);
    CloseHandle(child.hProcess);
    CloseHandle(child.hThread);
}

static void socket_owner_test(void) {
    WSADATA wsa;
    assert(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    SOCKET client = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    struct sockaddr_in addr = {.sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    int size = sizeof(addr);
    assert(listener != INVALID_SOCKET && client != INVALID_SOCKET);
    assert(bind(listener, (const struct sockaddr *)&addr, size) == 0 && listen(listener, 1) == 0);
    assert(getsockname(listener, (struct sockaddr *)&addr, &size) == 0);
    unsigned server_port = ntohs(addr.sin_port);
    assert(connect(client, (const struct sockaddr *)&addr, size) == 0);
    SOCKET accepted = accept(listener, NULL, NULL);
    assert(accepted != INVALID_SOCKET && getsockname(client, (struct sockaddr *)&addr, &size) == 0);
    unsigned port = ntohs(addr.sin_port);
    NetworkPolicy policy = {0};
    ServiceIdentity owner = {GetCurrentProcessId(), GetCurrentProcess()};
    ServiceIdentity absent = {0};
    assert(NetworkServiceListening(&owner, INADDR_LOOPBACK, server_port, false));
    assert(NetworkServiceFlow(&policy, INADDR_LOOPBACK, INADDR_LOOPBACK, port, server_port, &owner, false));
    assert(!NetworkServiceFlow(&policy, INADDR_LOOPBACK, INADDR_LOOPBACK, port, server_port, &absent, false));
    NetworkNewFlow(&policy, INADDR_LOOPBACK, INADDR_LOOPBACK, port, server_port);
    assert(NetworkServiceFlow(&policy, INADDR_LOOPBACK, INADDR_LOOPBACK, server_port, port, &owner, false));
    assert(NetworkLocalSocketPair(false, port, server_port, true));
    assert(NetworkLocalSocketPair(false, port, server_port, false));
    assert(NetworkLocalSocketPair(false, server_port, port, false));
    assert(!NetworkLocalSocketPair(false, 0, server_port, true));
    check_cross_process_pair(false, listener, server_port);
    closesocket(accepted);
    closesocket(client);
    closesocket(listener);

    struct sockaddr_in6 addr6 = {.sin6_family = AF_INET6, .sin6_addr = IN6ADDR_LOOPBACK_INIT};
    listener = socket(AF_INET6, SOCK_STREAM, IPPROTO_TCP);
    size = sizeof(addr6);
    assert(!bind(listener, (struct sockaddr*)&addr6, size) && !listen(listener, 1));
    assert(!getsockname(listener, (struct sockaddr*)&addr6, &size));
    check_cross_process_pair(true, listener, ntohs(addr6.sin6_port));
    closesocket(listener);
    WSACleanup();
}

static void policy_tests(void) {
    const char rules[] = "example.com:443";
    assert(!WhitelistLoadFromData(&g_Whitelist, &g_Blacklist, rules, strlen(rules)));
    DNS_RECORD records[3] = {0};
    records[0].wType = DNS_TYPE_CNAME;
    records[0].Flags.S.Section = DnsSectionAnswer;
    records[0].pName = "example.com";
    records[0].Data.CNAME.pNameHost = "cdn.example.test";
    records[0].dwTtl = 60;
    records[0].pNext = &records[1];
    records[1].wType = DNS_TYPE_A;
    records[1].Flags.S.Section = DnsSectionAnswer;
    records[1].pName = "cdn.example.test";
    records[1].Data.A.IpAddress = htonl(0xc0000201);
    records[1].dwTtl = 300;
    records[1].pNext = &records[2];
    records[2].wType = DNS_TYPE_A;
    records[2].Flags.S.Section = DnsSectionAnswer;
    records[2].pName = "other.example.test";
    records[2].Data.A.IpAddress = htonl(0xc0000202);
    warm_records = records;
    g_ServiceStopEvent = CreateEvent(NULL, TRUE, FALSE, NULL);
    resolve_policy_event = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(g_ServiceStopEvent && resolve_policy_event);
    PreResolveWhitelist();
    assert(cache_reads == 1 && WaitForSingleObject(resolve_policy_event, 0) == WAIT_TIMEOUT);
    IpAllowlistClear(&g_IpAllowlist);
    cold_cache = true;
    PreResolveWhitelist();
    assert(cache_reads == 2 && !g_IpAllowlist.count && !resolver_reads);
    assert(WaitForSingleObject(resolve_policy_event, 0) == WAIT_OBJECT_0 && ResetEvent(resolve_policy_event));
    resolve_policy(false);
    assert(resolver_reads == 1);
    records[1].wType = DNS_TYPE_AAAA;
    IpAddress v6 = Ip6((uint8_t[16]){0x20, 1, 0xd, 0xb8, [15] = 1});
    memcpy(&records[1].Data.AAAA.Ip6Address, v6.bytes, 16);
    g_BlockIpv6 = 0;
    resolve_policy(false);
    assert(resolver_reads == 3 && IpAllowlistContains(&g_IpAllowlist, v6));
    assert(!IpAllowlistLookup(&g_IpAllowlist, v6, time(NULL) + 61));
    g_BlockIpv6 = 1;
    CloseHandle(resolve_policy_event);
    CloseHandle(g_ServiceStopEvent);
    resolve_policy_event = NULL;
    g_ServiceStopEvent = NULL;
    warm_records = NULL;
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0xc0000201), 443, time(NULL)));
    assert(!IpAllowlistContains(&g_IpAllowlist, Ip4(0xc0000202)));
    assert(!WhitelistAllowsRequest(&g_Whitelist, &g_Blacklist, "other.test", Ip4(0xc0000201), 443));
    assert(!WhitelistAllowsRequest(&g_Whitelist, &g_Blacklist, NULL, Ip4(0xc0000201), 443));

    const uint8_t resolver_reply[] = {
        0,1, 0x81,0x80, 0,1, 0,3, 0,0, 0,0,
        1,'a',4,'t','e','s','t',0, 0,1,0,1,
        0xc0,12, 0,5,0,1, 0,0,0,30, 0,4, 1,'b',0xc0,14,
        1,'b',0xc0,14, 0,1,0,1, 0,0,0,60, 0,4, 192,0,2,1,
        1,'c',0xc0,14, 0,1,0,1, 0,0,0,90, 0,4, 192,0,2,2
    };
    DnsPacket answer = DnsParse(resolver_reply, sizeof(resolver_reply));
    assert(answer.is_valid && answer.answer_count == 1);
    assert(answer.answers[0].ttl == 30 && IpEqual(answer.answers[0].ip, Ip4(0xc0000201)));
    assert(DnsParse(resolver_reply, sizeof(resolver_reply) - 1).answer_count == 0);

    static PendingDns pending[512];
    DnsPacket q = {.is_valid = true, .header = {.transaction_id = 1},
                   .question = {.domain = "example.com", .type = 1, .qclass = 1}};
    assert(dns_exchange(pending, &q, false, Ip4(1), Ip4(2), 3, 53000));
    assert(!dns_exchange(pending, &q, true, Ip4(1), Ip4(2), 4, 53000));
    assert(!dns_exchange(pending, &q, true, Ip4(1), Ip4(7), 3, 53000));
    assert(dns_exchange(pending, &q, true, Ip4(1), Ip4(2), 3, 53000));
    assert(!dns_exchange(pending, &q, true, Ip4(1), Ip4(2), 3, 53000));

    NetworkPolicy policy = {.server = 0xc0000201, .server_port = 1984};
    assert(NetworkBootstrap(&policy, 7, false, 1, policy.server, true, 53001, 1984, NULL, 0));
    assert(!NetworkBootstrap(&policy, 7, false, 1, 0x0a000002, true, 53001, 1984, NULL, 0));
    assert(NetworkBootstrap(&policy, 7, false, 0, UINT32_MAX, false, 68, 67, NULL, 0));
    assert(!NetworkBootstrap(&policy, 7, false, 0, 0xc0000203, false, 68, 67, NULL, 0));
    WhitelistFree(&g_Whitelist);
    WhitelistFree(&g_Blacklist);
    IpAllowlistFree(&g_IpAllowlist);
}

int main(int argc, char** argv) {
    if (argc == 4 && !strcmp(argv[1], "--peer")) return peer_process(atoi(argv[3]), (unsigned)atoi(argv[2]));
    socket_owner_test();
    policy_tests();
    direct_dns_test();
    HANDLE ready = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(ready);
    fail_open = 1;
    assert(FirewallServiceThread(ready) != STATUS_OK);
    fail_open = 0;
    fail_setup = 1;
    assert(FirewallServiceThread(ready) != STATUS_OK);
    fail_setup = 0;
    assert(WaitForSingleObject(ready, 0) == WAIT_TIMEOUT);
    CloseHandle(ready);
    check_response(1, 0x0100, 0, 0);
    check_response(28, 0x0100, 1, 0);
    check_response(65, 0x0120, 1, 0);
    check_response(1, 0, 0, 0);
    check_response(1, 0x0100, 0, 1);

    make_query(1, 0x0100, 1);
    g_FiltrationEnabled = 0;
    assert_passthrough();
    make_query(1, 0x0100, 0);
    input_addr.Outbound = 0;
    assert_passthrough();
    make_query(1, 0x8180, 0);
    run_packet();
    assert(!send_count);
    make_query(1, 0x0100, 0);
    DnsHeader* dns = (DnsHeader*)(input + 28);
    dns->question_count = htons(2);
    run_packet();
    assert(!send_count);
    make_query(1, 0x0100, 0);
    input[41] = 'X';
    assert_passthrough();
    make_query(1, 0x0100, 0);
    input[input_len - 1] = 3;
    run_packet();
    assert(!send_count);

    uint8_t malformed[32] = {0};
    malformed[5] = 1;
    malformed[12] = 0xC0; malformed[13] = 12;
    assert(DnsGetQuestionEnd(malformed, sizeof(malformed)) == 0);
    malformed[12] = 64;
    assert(DnsGetQuestionEnd(malformed, sizeof(malformed)) == 0);
    malformed[12] = 20;
    assert(DnsGetQuestionEnd(malformed, sizeof(malformed)) == 0);
    make_query(1, 0x0100, 0);
    assert(DnsGetQuestionEnd(input + 28, input_len - 29) == 0);
    puts("DNS canary replies, routing, checksums and passthrough passed");
    return 0;
}
