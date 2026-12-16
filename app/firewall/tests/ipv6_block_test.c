#include <assert.h>
#include <stdio.h>

// Exercise the firewall request dispatcher without loading the WinDivert driver.
#include "../src/ipc.c"

Whitelist g_Whitelist = {0};
Whitelist g_Blacklist = {0};
IpAllowlist g_IpAllowlist = {0};
IpAllowlist g_IpBlocklist = {0};
HANDLE g_ServiceStopEvent = NULL;
SRWLOCK g_AllowlistLock = SRWLOCK_INIT;
volatile int g_FiltrationEnabled = 1;
volatile LONG g_BlockIpv6 = 1;
volatile LONG g_FilterEpoch = 0;

static int load_result, resolutions;
int LoadWhiteList(char* path) { (void)path; return load_result; }
void PreResolveWhitelist(void) { ++resolutions; }

static void request(const char* command, const char* expected) {
    HANDLE reader, writer;
    assert(CreatePipe(&reader, &writer, NULL, 0));
    char input[4096];
    snprintf(input, sizeof(input), "%s", command);
    assert(parse_and_execute(writer, input, strlen(input)) == 0);
    char response[4096] = {0};
    DWORD received;
    assert(ReadFile(reader, response, sizeof(response) - 1, &received, NULL));
    assert(strcmp(response, expected) == 0);
    CloseHandle(reader);
    CloseHandle(writer);
}

static int authorize_fixture(HANDLE pipe) {
    (void)pipe;
    return 1;
}

static void check_ipc_shutdown(void) {
    char name[128];
    snprintf(name, sizeof(name), "\\\\.\\pipe\\BigBrother.Firewall.Test.%lu", GetCurrentProcessId());
    HANDLE stop = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(stop);
    assert(start_workers(name, stop, authorize_fixture) == 0);
    HANDLE idle = CreateFileA(name, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
    HANDLE unread = CreateFileA(name, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
    assert(idle != INVALID_HANDLE_VALUE && unread != INVALID_HANDLE_VALUE);
    DWORD written, available = 0;
    assert(WriteFile(unread, "PING", 4, &written, NULL) && written == 4);
    for (int attempt = 0; attempt < 200 && !available; ++attempt) {
        assert(PeekNamedPipe(unread, NULL, 0, NULL, &available, NULL));
        if (!available) Sleep(10);
    }
    assert(available);
    ULONGLONG started = GetTickCount64();
    assert(IpcStop() == ERROR_SUCCESS);
    assert(GetTickCount64() - started < 5000);
    CloseHandle(idle);
    CloseHandle(unread);
    ResetEvent(stop);
    assert(start_workers(name, stop, authorize_fixture) == 0);
    assert(IpcStop() == ERROR_SUCCESS);
    CloseHandle(stop);
}

int main(void) {
    check_ipc_shutdown();
    const char rules[] = "[10]*.example.test:443\n[10]!private.example.test:443\n192.0.2.1:22";
    assert(!WhitelistLoadFromData(&g_Whitelist, &g_Blacklist, rules, strlen(rules)));
    char allowed[] = "www.example.test\n192.0.2.7\n443";
    char denied[] = "private.example.test\n192.0.2.7\n443";
    char unrelated[] = "other.test\n192.0.2.7\n443";
    char literal[] = "192.0.2.1\n192.0.2.1\n22";
    char mismatch[] = "192.0.2.2\n192.0.2.1\n22";
    assert(!strcmp(web_decision(allowed), "ALLOW\n"));
    assert(!strcmp(web_decision(denied), "DENY\n"));
    assert(!strcmp(web_decision(unrelated), "DENY\n"));
    assert(!strcmp(web_decision(literal), "ALLOW\n"));
    assert(!strcmp(web_decision(mismatch), "DENY\n"));
    IpcSetWhitelist(NULL, 0);
    load_result = -1;
    request("RELOAD\n", "ERROR\nfailed to reload whitelist\n");
    assert(resolutions == 0);
    load_result = 0;
    request("RELOAD\n", "OK\n");
    assert(resolutions == 1);
    request("SET_WHITELIST\nexample.com:443", "OK\n");
    request("SET_FILTRATION\n0", "OK\n");
    assert(IpAllowlistAdd(&g_IpAllowlist, Ip4(0xc0000201), "example.com", 90) == 0);
    request("SET_FILTRATION\n1", "OK\n");
    request("SET_FILTRATION\n1", "OK\n");
    time_t now = time(NULL);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0xc0000201), 443, now));
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0xc0000201), 80, now));
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0xc0000201), 443, now + 91));
    request("GET_IPV6_BLOCK\n", "1\n");
    LONG before = g_FilterEpoch;
    request("SET_IPV6_BLOCK\n0", "OK\n");
    assert(g_FilterEpoch == before + 1);
    request("SET_IPV6_BLOCK\n0", "OK\n");
    assert(g_FilterEpoch == before + 1);
    assert(g_BlockIpv6 == 0);
    assert(g_FiltrationEnabled == 1);
    request("GET_IPV6_BLOCK\n", "0\n");
    request("SET_IPV6_BLOCK\ninvalid", "ERROR\nexpected value 0 or 1\n");
    assert(g_BlockIpv6 == 0);
    request("SET_IPV6_BLOCK\n", "ERROR\nexpected value 0 or 1\n");
    assert(g_BlockIpv6 == 0);
    request("SET_IPV6_BLOCK\n1", "OK\n");
    assert(g_BlockIpv6 == 1 && g_FilterEpoch == before + 2);
    request("SET_WHITELIST\n[2][fd42::1]:80\n![fd42::2]\n", "OK\n");
    request("SET_WHITELIST\n[fd42::1%7]\n", "ERROR\nfailed to set whitelist\n");
    request("GET_WHITELIST\n", "WHITELIST\n[2][fd42::1]:80\n![fd42::2]\n");
    assert(g_FiltrationEnabled == 1);
    request("SET_WHITELIST\n1.1.1.1:{0-1023|5432|2000-3000}\n!1.1.1.1:443|80\n", "OK\n");
    request("GET_WHITELIST\n", "WHITELIST\n1.1.1.1:{0-1023|5432|2000-3000}\n!1.1.1.1:443|80\n");
    request("SET_WHITELIST\n1.1.1.1:65536\n", "ERROR\nfailed to set whitelist\n");
    request("GET_WHITELIST\n", "WHITELIST\n1.1.1.1:{0-1023|5432|2000-3000}\n!1.1.1.1:443|80\n");
    char long_rule[2048] = "1.1.1.1:{";
    for (int i = 0; i < 100; i++) strcat(long_rule, "80|");
    strcat(long_rule, "65535}");
    char command[4096], expected[4096];
    snprintf(command, sizeof(command), "SET_WHITELIST\n%s\n", long_rule);
    request(command, "OK\n");
    snprintf(expected, sizeof(expected), "WHITELIST\n%s\n", long_rule);
    request("GET_WHITELIST\n", expected);
    request("SET_WHITELIST\n!\"github\"\n", "OK\n");
    assert(IpAllowlistAdd(&g_IpBlocklist, Ip4(0x01010101), "api.github.com", 300) == 0);
    request("SET_WHITELIST\n[10]\n*.github.com:443\n[20]!gist.github.com\n[0]!\"github\"\n", "OK\n");
    request("GET_WHITELIST\n", "WHITELIST\n[10]*.github.com:443\n[20]!gist.github.com\n!\"github\"\n");
    assert(g_IpBlocklist.count == 1);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0x01010101), 443, time(NULL)));
    request("SET_WHITELIST\nexample.com\n[10]\n", "ERROR\nfailed to set whitelist\n");
    request("GET_WHITELIST\n", "WHITELIST\n[10]*.github.com:443\n[20]!gist.github.com\n!\"github\"\n");
    request("SET_WHITELIST\n[10]*.github.com:443\n", "OK\n");
    assert(g_IpBlocklist.count == 1);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0x01010101), 443, time(NULL)));
    request("SET_WHITELIST\n!\"github\"\n", "OK\n");
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist, Ip4(0x01010101), 443, time(NULL)));
    request("SET_WHITELIST\n", "OK\n");
    request("GET_WHITELIST\n", "WHITELIST\n");
    WhitelistFree(&g_Whitelist);
    WhitelistFree(&g_Blacklist);
    IpAllowlistFree(&g_IpAllowlist);
    IpAllowlistFree(&g_IpBlocklist);
    puts("IPv6 blocking and port-rule IPC tests passed");
    return 0;
}
