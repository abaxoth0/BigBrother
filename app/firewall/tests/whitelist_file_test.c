#define main firewall_main
#include "../src/firewall.c"
#undef main

static void write_policy(const char* path, const char* rules) {
    FILE* file = fopen(path, "w");
    assert(file);
    assert(fputs(rules, file) >= 0);
    assert(fclose(file) == 0);
}

static void application_exclusions(void) {
    const IpAddress ip = Ip4(0xc0000207);
    const time_t now = time(NULL);
    assert(!application_excluded(ip, 28691, now));
    assert(!WhitelistAdd(&g_Blacklist, "192.0.2.7:28691"));
    assert(application_excluded(ip, 28691, now));
    assert(!application_excluded(ip, 28692, now));
    assert(!application_excluded(Ip4(0xc0000208), 28691, now));
    assert(!WhitelistAdd(&g_Blacklist, "*.example:28692"));
    assert(!IpAllowlistAdd(&g_IpBlocklist, ip, "private.example", 60));
    assert(application_excluded(ip, 28692, now));
    assert(!application_excluded(ip, 28692, now + 65));
    IpAllowlistFree(&g_IpBlocklist);
    WhitelistFree(&g_Blacklist);
}

int main(void) {
    application_exclusions();
    char directory[MAX_PATH], path[MAX_PATH];
    assert(GetTempPathA(sizeof(directory), directory));
    assert(GetTempFileNameA(directory, "bbw", 0, path));
    char rules[2048] = "1.1.1.1:{";
    for (int i = 0; i < 100; i++) strcat(rules, "80|");
    strcat(rules, "65535}\n!1.1.1.1:443\nEXAMPLE.COM:443\n");
    write_policy(path, rules);
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(g_Whitelist.count == 2 && g_Blacklist.count == 1);
    assert(g_Whitelist.entries[0].port_count == 101);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                           Ip4(0x01010101), 80, time(NULL)));
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                            Ip4(0x01010101), 443, time(NULL)));
    assert(IpAllowlistAdd(&g_IpAllowlist, Ip4(0x02020202), "Example.Com", 300) == 0);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                           Ip4(0x02020202), 443, time(NULL)));
    assert(IpAllowlistAdd(&g_IpBlocklist, Ip4(0x01010101), "1.1.1.1", 300) == 0);
    HANDLE lock = CreateFileA(path, GENERIC_READ, 0, NULL, OPEN_EXISTING, 0, NULL);
    assert(lock != INVALID_HANDLE_VALUE);
    assert(LoadWhiteList(path) == STATUS_FAILED_TO_READ_WHITELIST);
    assert(g_Whitelist.count == 2 && g_Blacklist.count == 1 && g_IpAllowlist.count == 1);
    assert(g_IpBlocklist.count == 1);
    CloseHandle(lock);
    assert(DeleteFileA(path));
    assert(LoadWhiteList(path) == STATUS_FAILED_TO_READ_WHITELIST);
    assert(GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES);
    assert(g_Whitelist.count == 2 && g_Blacklist.count == 1 && g_IpAllowlist.count == 1);
    write_policy(path, "1.1.1.1:65536\n");
    assert(LoadWhiteList(path) == STATUS_FAILED_TO_READ_WHITELIST);
    assert(g_Whitelist.count == 2 && g_Blacklist.count == 1);
    assert(g_IpAllowlist.count == 1);
    write_policy(path, "EXAMPLE.COM:80\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                            Ip4(0x02020202), 443, time(NULL)));
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                           Ip4(0x02020202), 80, time(NULL)));
    write_policy(path, "# default\n[10]\nEXAMPLE.COM:443\n[0]!example.com:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(g_Whitelist.count == 1 && g_Whitelist.entries[0].priority == 10);
    assert(WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                           Ip4(0x02020202), 443, time(NULL)));
    write_policy(path, "[0]\nEXAMPLE.COM:443\n!example.com:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!WhitelistAllows(&g_Whitelist, &g_Blacklist, &g_IpAllowlist, &g_IpBlocklist,
                            Ip4(0x02020202), 443, time(NULL)));
    write_policy(path, "example.com:443\nother.example:443\n!private.example:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(IpAllowlistAdd(&g_IpAllowlist, Ip4(0x02020202), "example.com", 90) == 0);
    WebDestination dest = {Ip4(0x02020202), 443, time(NULL), false};
    assert(allowed_web_name(NULL, false, &dest));
    assert(allowed_web_name("example.com", false, &dest));
    assert(!allowed_web_name("other.example", false, &dest));
    assert(!allowed_web_name("private.example", false, &dest));
    assert(allowed_web_name("example.com", true, &dest));
    assert(!allowed_web_name("other.example", true, &dest));
    dest.reject_ech = true;
    assert(!allowed_web_name("example.com", true, &dest));
    assert(allowed_web_name("example.com", false, &dest));
    dest.reject_ech = false;
    write_policy(path, "[20]*.com:443\nexample.com:80\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(allowed_web_name("example.com", false, &dest));
    assert(allowed_web_name("example.com", true, &dest));
    assert(!allowed_web_name("other.com", true, &dest));
    write_policy(path, "\"example\":443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!allowed_web_name("example.com", true, &dest));
    write_policy(path, "[20]*.com:443\nexample.com:443\n!example.com:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(allowed_web_name("example.com", true, &dest));
    write_policy(path, "*.com:443\n!example.com:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!allowed_web_name("example.com", true, &dest));
    write_policy(path, "[10]example.com:443\n[10]!2.2.2.2:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!allowed_web_name("example.com", true, &dest));
    write_policy(path, "[11]example.com:443\n[10]!2.2.2.2:443\n");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(allowed_web_name("example.com", true, &dest));
    dest.now += 91;
    assert(!allowed_web_name("example.com", true, &dest));
    assert(!allowed_web_name("example.com", false, &dest));
    write_policy(path, "");
    assert(LoadWhiteList(path) == STATUS_OK);
    assert(!g_Whitelist.count && !g_Blacklist.count && !g_IpAllowlist.count);
    assert(DeleteFileA(path));
    snprintf(g_WhitelistPath, sizeof(g_WhitelistPath), "%s", path);
    assert(GetTempFileNameA(directory, "bbi", 0, g_ConfigPath));
    g_BlockIpv6 = 0;
    assert(load_initial_policy() == STATUS_OK);
    assert(GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES);
    assert(g_BlockIpv6 == 1);
    assert(WritePrivateProfileStringA("filtration", "block_ipv6", "0", g_ConfigPath));
    assert(load_initial_policy() == STATUS_OK && !g_BlockIpv6);
    assert(WritePrivateProfileStringA("filtration", "block_ipv6", "0bad", g_ConfigPath));
    assert(load_initial_policy() == STATUS_OK && g_BlockIpv6);
    assert(DeleteFileA(g_ConfigPath));
    write_policy(path, "example.com\n");
    assert(load_initial_policy() == STATUS_OK);
    assert(g_Whitelist.count == 1);
    assert(DeleteFileA(path));
    WhitelistFree(&g_Whitelist);
    WhitelistFree(&g_Blacklist);
    IpAllowlistFree(&g_IpAllowlist);
    IpAllowlistFree(&g_IpBlocklist);
    puts("Whitelist file loading, long rules, case folding and port updates passed");
    return 0;
}
