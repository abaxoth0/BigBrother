#include "../src/ipc_daemon.cpp"
#include <assert.h>

#include <filesystem>
#include <fstream>

enum class Fault { none, allocation, read, write, flush, close };
static Fault fault;

static int read_byte(FILE* input) {
    if (fault == Fault::allocation) throw std::bad_alloc();
    if (fault == Fault::read) return EOF;
    return fgetc(input);
}
static int read_error(FILE* input) { return fault == Fault::read || ferror(input); }
static BOOL write_bytes(HANDLE file, LPCVOID data, DWORD size, LPDWORD count, LPOVERLAPPED overlap) {
    if (fault == Fault::write) size = 0;
    return WriteFile(file, data, size, count, overlap);
}
static BOOL flush(HANDLE file) { return fault != Fault::flush && FlushFileBuffers(file); }
static BOOL close_output(HANDLE file) { return CloseHandle(file) && fault != Fault::close; }
#define fgetc read_byte
#define ferror read_error
#define WriteFile write_bytes
#define FlushFileBuffers flush
#define CloseHandle close_output
#include "../src/ini_file.cpp"
#undef CloseHandle
#undef FlushFileBuffers
#undef WriteFile
#undef ferror
#undef fgetc

HANDLE g_ServiceStopEvent = INVALID_HANDLE_VALUE;
static const char* fingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
static const char* token = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
static void fixture(const char* content) {
    char dir[MAX_PATH], path[MAX_PATH];
    get_exe_path(dir, sizeof(dir));
    strncat(dir, "\\config", sizeof(dir) - strlen(dir) - 1);
    CreateDirectory(dir, NULL);
    build_ini_path(path, sizeof(path));
    FILE* file = fopen(path, "w");
    assert(file);
    assert(fputs(content, file) >= 0);
    assert(fclose(file) == 0);
}
static void value(const char* section, const char* key, const char* expected) {
    char out[128] = {};
    assert(ini_get_string(section, key, out, sizeof(out)));
    assert(strcmp(out, expected) == 0);
}
int main(void) {
    fixture("[server]\naddress=127.0.0.1\nname=Dev\nport=1984\n\n[filtration]\nauto_disable=1\n\n[client]\nusername=dev\n\n[discovery]\nenabled=1\n\n[network]\nauto=1\n");
    assert(ini_set_string("server", "fingerprint", fingerprint) == 0);
    assert(ini_set_string("client", "token", token) == 0);
    value("server", "fingerprint", fingerprint);
    value("client", "token", token);
    char out[128];
    assert(!ini_get_string("network", "fingerprint", out, sizeof(out)));
    assert(!ini_get_string("network", "token", out, sizeof(out)));
    value("network", "auto", "1");

    char broken[1024];
    snprintf(broken, sizeof(broken), "[server]\naddress=127.0.0.1\n[client]\nusername=dev\n[network]\nauto=1\nfingerprint=%s\ntoken=%s\n", fingerprint, token);
    fixture(broken);
    value("server", "fingerprint", fingerprint); // Reading repairs legacy placement.
    value("client", "token", token);
    assert(!ini_get_string("network", "fingerprint", out, sizeof(out)));
    assert(!ini_get_string("network", "token", out, sizeof(out)));
    value("network", "auto", "1");

    fixture("[discovery]\nenabled=1\n[network]\nenabled=0\n");
    assert(ini_set_string("discovery", "enabled", "2") == 0);
    value("discovery", "enabled", "2");
    value("network", "enabled", "0");
    fixture("[server]\n[network]\nauto=1");
    assert(ini_set_string("server", "fingerprint", fingerprint) == 0);
    value("server", "fingerprint", fingerprint);
    value("network", "auto", "1");
    fixture("[server]");
    assert(ini_set_string("server", "fingerprint", fingerprint) == 0);
    value("server", "fingerprint", fingerprint);

    snprintf(broken, sizeof(broken), "[server]\nfingerprint=\n[client]\ntoken=\n[network]\nfingerprint=%s\ntoken=%s\n", fingerprint, token);
    fixture(broken);
    value("server", "fingerprint", ""); // An explicit clear must not be undone.
    value("client", "token", "");

    snprintf(broken, sizeof(broken), "[server]\n[network]\nfingerprint=%s\n[other]\nfingerprint=CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC\n", fingerprint);
    fixture(broken);
    value("server", "fingerprint", "AMBIGUOUS_MISPLACED_CREDENTIAL");
    fixture("[server]\n[network]\nfingerprint=bad-pin\n");
    value("server", "fingerprint", "INVALID_MISPLACED_CREDENTIAL");
    fixture("[server]\naddress=old\n[client]\ntoken=keep\n");
    char path[MAX_PATH];
    build_ini_path(path, sizeof(path));
    auto contents = [&] {
        std::ifstream input(path, std::ios::binary);
        return std::string(std::istreambuf_iterator<char>(input), {});
    };
    const auto original = contents();
    for (auto failure : {Fault::allocation, Fault::read, Fault::write, Fault::flush, Fault::close}) {
        fault = failure;
        assert(ini_set_string("server", "address", "new") != 0);
        fault = Fault::none;
        assert(contents() == original);
    }
    load_server_ip();
    HANDLE locked = CreateFileA(path, GENERIC_READ, FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    assert(locked != INVALID_HANDLE_VALUE);
    assert(SetServerIp("new") != 0 && strcmp(GetServerIp(), "old") == 0);
    value("client", "token", "UNREADABLE_CONFIGURATION");
    CloseHandle(locked);
    assert(contents() == original);
    assert(ini_set_string("server", "address", "first\nsecond=other") != 0);
    assert(contents() == original);
    assert(SetServerIp("new") == 0);
    value("server", "address", "new");
    value("client", "token", "keep");
    assert(SetFallbackWhitelistEnabled(0) == 0);
    g_fallback_whitelist_enabled = 1;
    LoadFallbackWhitelistPreference();
    assert(!IsFallbackWhitelistEnabled());

    puts("INI section and misplaced-credential repair tests passed");
    return 0;
}
