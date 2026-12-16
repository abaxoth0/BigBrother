#include <assert.h>
#include "../src/application_tcp.c"

static void image_hash(const char* image, char hex[65]) {
    FILE* file = fopen(image, "rb");
    assert(file && !fseek(file, 0, SEEK_END));
    long length = ftell(file);
    assert(length > 0);
    rewind(file);
    BYTE* bytes = malloc(length);
    assert(bytes && fread(bytes, 1, length, file) == (size_t)length);
    fclose(file);
    BYTE digest[32];
    DWORD size = sizeof(digest);
    assert(CryptHashCertificate2(L"SHA256", 0, NULL, bytes, length, digest, &size) && size == 32);
    free(bytes);
    for (unsigned i = 0; i < size; ++i) {
        sprintf(hex + i * 2, "%02x", digest[i]);
    }
}

static ApplicationTcp* load(const char* config, const char* endpoint, const char* path, const char* digest) {
    FILE* file = fopen(config, "w");
    assert(file);
    fprintf(file, "[application_tcp]\nqa=%s|%s|%s\n", endpoint, path, digest);
    assert(!fclose(file));
    return ApplicationTcpLoad(config);
}

static void check_owner(ApplicationTcp* policy, bool allowed) {
    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    struct sockaddr_in addr = {.sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    int len = sizeof(addr);
    assert(!bind(listener, (struct sockaddr*)&addr, len) && !listen(listener, 1));
    assert(!getsockname(listener, (struct sockaddr*)&addr, &len));
    uint16_t dport = ntohs(addr.sin_port);
    SOCKET client = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    assert(!connect(client, (struct sockaddr*)&addr, len));
    SOCKET peer = accept(listener, NULL, NULL);
    assert(peer != INVALID_SOCKET);
    assert(!getsockname(client, (struct sockaddr*)&addr, &len));
    uint16_t sport = ntohs(addr.sin_port);
    uint32_t ip = INADDR_LOOPBACK;
    assert(NetworkTcpOwner(ip, ip, sport, dport) == GetCurrentProcessId());
    assert(!ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip), sport, dport));
    /* Only the test can substitute the local endpoint after the loader rejects loopback. */
    policy->rules[0].ip = Ip4(ip);
    policy->rules[0].port = dport;
    assert(ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip), sport, dport) == allowed);
    assert(!ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip), sport, dport + 1));
    assert(!ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip + 1), sport, dport));
    assert(ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip), sport, dport) == allowed);
    ApplicationTcpForget(policy, sport);
    closesocket(client);
    closesocket(peer);
    closesocket(listener);
    for (unsigned attempt = 0; attempt < 100 && NetworkTcpOwner(ip, ip, sport, dport); ++attempt) {
        Sleep(10);
    }
    assert(!ApplicationTcpAllowed(policy, Ip4(ip), Ip4(ip), sport, dport));
}

static void check_owner6(ApplicationTcp* policy, bool allowed) {
    SOCKET listener = socket(AF_INET6, SOCK_STREAM, IPPROTO_TCP);
    IN6_ADDR ip = IN6ADDR_LOOPBACK_INIT;
    struct sockaddr_in6 addr = {.sin6_family = AF_INET6, .sin6_addr = ip};
    int len = sizeof(addr);
    assert(!bind(listener, (struct sockaddr*)&addr, len) && !listen(listener, 1));
    assert(!getsockname(listener, (struct sockaddr*)&addr, &len));
    uint16_t dport = ntohs(addr.sin6_port);
    SOCKET client = socket(AF_INET6, SOCK_STREAM, IPPROTO_TCP);
    assert(!connect(client, (struct sockaddr*)&addr, len));
    SOCKET peer = accept(listener, NULL, NULL);
    assert(peer != INVALID_SOCKET);
    assert(!getsockname(client, (struct sockaddr*)&addr, &len));
    uint16_t sport = ntohs(addr.sin6_port);
    assert(NetworkTcpOwner6(&ip, &ip, sport, dport) == GetCurrentProcessId());
    assert(NetworkLocalSocketPair(true, sport, dport, true));
    assert(NetworkLocalSocketPair(true, sport, dport, false));
    assert(NetworkLocalSocketPair(true, dport, sport, false));
    assert(!ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&ip), sport, dport));
    policy->rules[0].ip = Ip6(&ip);
    policy->rules[0].port = dport;
    assert(ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&ip), sport, dport) == allowed);
    assert(!ApplicationTcpAllowed(policy, Ip4(0), Ip4(0), sport, dport));
    assert(!ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&ip), sport, dport + 1));
    IN6_ADDR other = ip;
    other.s6_addr[8] = 1;
    assert(!ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&other), sport, dport));
    assert(!ApplicationTcpAllowed(policy, Ip6(&other), Ip6(&ip), sport, dport));
    assert(ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&ip), sport, dport) == allowed);
    ApplicationTcpForget(policy, sport);
    closesocket(client);
    closesocket(peer);
    closesocket(listener);
    for (unsigned attempt = 0; attempt < 100 && NetworkTcpOwner6(&ip, &ip, sport, dport); ++attempt) {
        Sleep(10);
    }
    assert(!ApplicationTcpAllowed(policy, Ip6(&ip), Ip6(&ip), sport, dport));
}

static void worker(void) {
    WSADATA data;
    assert(!WSAStartup(MAKEWORD(2, 2), &data));
    char image[MAX_PATH], copy[MAX_PATH], config[MAX_PATH], folder[MAX_PATH], sha[65];
    assert(GetModuleFileNameA(NULL, image, sizeof(image)));
    strcpy(folder, image);
    *strrchr(folder, '\\') = 0;
    snprintf(config, sizeof(config), "%s\\rules.ini", folder);
    snprintf(copy, sizeof(copy), "%s\\copy.exe", folder);
    assert(CopyFileA(image, copy, TRUE));
    image_hash(image, sha);
    const char* endpoint = "192.0.2.7:28691";
    assert(!load(config, endpoint, image, sha));
    assert(SetEnvironmentVariableA("ProgramFiles", folder));
    const char* invalid[] = {
        "*.example.com:443", "127.0.0.1:80",     "0.0.0.0:80",       "192.0.2.7:0",
        "192.0.2.7:53",      "192.0.2.7:65536",  "192.0.2.7:*",      "224.0.0.1:80",
        "192.0.2.7:80-81",   "[::1]:443",        "[::]:443",         "[::ffff:192.0.2.7]:443",
        "[fe80::a]:443",     "[fe80::1%12]:443", "[ff02::1]:443",    "[2001:db8::1%1]:443",
        "[2001:db8::1]",     "[2001:db8::1]443", "[2001:db8::1]:53", "[2001:db8::1]:65536",
        "2001:db8::1:443",   "[192.0.2.7]:80",   "[fd00::7]:0",      "[fd00::7]:80-81"};
    for (size_t i = 0; i < _countof(invalid); ++i) {
        assert(!load(config, invalid[i], image, sha));
    }
    assert(!load(config, endpoint, image, sha + 1));
    char orig = sha[0];
    sha[0] = orig == '0' ? '1' : '0';
    assert(!load(config, endpoint, image, sha));
    sha[0] = orig;
    ApplicationTcp* approved = load(config, endpoint, image, sha);
    assert(approved && approved->count == 1 && !approved->rules[0].ip.v6 &&
           IpEqual(approved->rules[0].ip, Ip4(0xc0000207)) && approved->rules[0].port == 28691);
    check_owner(approved, true);
    ApplicationTcpClose(approved);
    ApplicationTcp* other = load(config, endpoint, copy, sha);
    assert(other);
    check_owner(other, false);
    ApplicationTcpClose(other);
    approved = load(config, "[2001:db8:0:1::a]:443", image, sha);
    IN6_ADDR expected;
    assert(InetPtonW(AF_INET6, L"2001:db8:0:1::a", &expected) == 1);
    assert(approved && approved->count == 1 && approved->rules[0].ip.v6 &&
           IpEqual(approved->rules[0].ip, Ip6(&expected)) && approved->rules[0].port == 443);
    check_owner6(approved, true);
    ApplicationTcpClose(approved);
    other = load(config, "[fd00::7]:28691", copy, sha);
    assert(other && other->rules[0].ip.v6);
    check_owner6(other, false);
    ApplicationTcpClose(other);
    assert(DeleteFileA(copy));
    assert(DeleteFileA(config));
    WSACleanup();
}

int main(int argc, char** argv) {
    if (argc == 2 && !strcmp(argv[1], "--worker")) {
        worker();
        return 0;
    }
    char temp[MAX_PATH], dir[MAX_PATH], exe[MAX_PATH], image[MAX_PATH];
    assert(GetTempPathA(MAX_PATH, temp));
    assert(GetTempFileNameA(temp, "bbe", 0, dir) && DeleteFileA(dir));
    assert(CreateDirectoryA(dir, NULL));
    assert(GetModuleFileNameA(NULL, image, MAX_PATH));
    snprintf(exe, MAX_PATH, "%s\\Test Program.exe", dir);
    assert(CopyFileA(image, exe, TRUE));
    STARTUPINFOA startup = {.cb = sizeof(startup)};
    PROCESS_INFORMATION process;
    char args[] = "probe --worker";
    assert(CreateProcessA(exe, args, NULL, NULL, FALSE, 0, NULL, dir, &startup, &process));
    assert(WaitForSingleObject(process.hProcess, 30000) == WAIT_OBJECT_0);
    DWORD code;
    assert(GetExitCodeProcess(process.hProcess, &code) && !code);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    assert(DeleteFileA(exe) && RemoveDirectoryA(dir));
    puts("Application endpoint policy, hash, path and socket ownership passed");
    return 0;
}
