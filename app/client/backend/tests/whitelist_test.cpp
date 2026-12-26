#include "../include/ipc_daemon.h"
#include "../include/ipc_client.h"
#include "backend_client.h"
#include "process_monitors.h"
#include "resource.h"
#include "runtime.h"
#include <assert.h>
#include <filesystem>
#include <stdio.h>
#include <string.h>

HANDLE g_ServiceStopEvent = INVALID_HANDLE_VALUE;
static HANDLE ready;

static const struct {
    const char* firewall;
    const char* frontend;
} cases[] = {
    {"WHITELIST\nexample.com\n!blocked.com\n", "OK\n11\nexample.com\n12\n!blocked.com\n\n"},
    {"WHITELIST\n", "OK\n\n"},
    {"ERROR\nfailed to get whitelist\n", "ERROR\n24\ninvalid whitelist format\n\n"},
    {"WHITELIST\n", "OK\n\n"},
    {"WHITELIST\nexample.org\n", "OK\n11\nexample.org\n\n"},
};

static HANDLE new_firewall_pipe(void) {
    HANDLE pipe = CreateNamedPipeA("\\\\.\\pipe\\" DAEMON_PIPE_NAME,
        PIPE_ACCESS_DUPLEX, PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT,
        2, 4096, 4096, 0, NULL);
    assert(pipe != INVALID_HANDLE_VALUE);
    return pipe;
}

static DWORD WINAPI firewall(LPVOID context) {
    (void)context;
    HANDLE pipe = new_firewall_pipe();
    SetEvent(ready);
    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
        assert(ConnectNamedPipe(pipe, NULL) || GetLastError() == ERROR_PIPE_CONNECTED);
        char request[64] = {};
        DWORD count;
        assert(ReadFile(pipe, request, sizeof(request) - 1, &count, NULL));
        assert(strcmp(request, "GET_WHITELIST\n") == 0);
        HANDLE next = i + 1 < sizeof(cases) / sizeof(cases[0]) ? new_firewall_pipe() : INVALID_HANDLE_VALUE;
        assert(WriteFile(pipe, cases[i].firewall, (DWORD)strlen(cases[i].firewall), &count, NULL));
        FlushFileBuffers(pipe);
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
        pipe = next;
    }
    return 0;
}

static DWORD WINAPI watchdog(LPVOID context) {
    (void)context;
    Sleep(15000);
    fputs("FAIL: whitelist pipe test timed out\n", stderr);
    ExitProcess(1);
    return 0;
}

static HANDLE connect_frontend(void) {
    DWORD started = GetTickCount();
    do {
        HANDLE pipe = CreateFileA("\\\\.\\pipe\\BigBrother.Client.Backend",
            GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
        if (pipe != INVALID_HANDLE_VALUE) return pipe;
        Sleep(10);
    } while (GetTickCount() - started < 5000);
    assert(!"Backend pipe unavailable");
    return INVALID_HANDLE_VALUE;
}

static std::string frontend_request(const char* command) {
    client::Handle pipe(connect_frontend());
    DWORD count;
    assert(WriteFile(pipe.get(), command, (DWORD)strlen(command), &count, NULL));

    std::string response;
    char buffer[4096];
    while (ReadFile(pipe.get(), buffer, sizeof(buffer), &count, NULL) && count) {
        response.append(buffer, count);
    }

    return response;
}

static DWORD WINAPI delayed_backend(LPVOID) {
    Sleep(150);
    client::Handle pipe(CreateNamedPipeW(L"\\\\.\\pipe\\BigBrother.Client.Backend", PIPE_ACCESS_DUPLEX,
        PIPE_TYPE_BYTE | PIPE_WAIT, 1, 4096, 4096, 0, nullptr));
    assert(pipe);
    assert(ConnectNamedPipe(pipe.get(), nullptr) || GetLastError() == ERROR_PIPE_CONNECTED);
    char request[64]{};
    DWORD count = 0;
    assert(ReadFile(pipe.get(), request, sizeof(request) - 1, &count, nullptr));
    assert(!strcmp(request, "GET_SERVER_PORT\n\n"));
    const char response[] = "OK\n4\n1984\n\n";
    assert(WriteFile(pipe.get(), response, sizeof(response) - 1, &count, nullptr));
    assert(FlushFileBuffers(pipe.get()));
    return 0;
}

int main(int argc, char** argv) {
    HANDLE timeout = CreateThread(NULL, 0, watchdog, NULL, 0, NULL);
    assert(timeout);
    CloseHandle(timeout);
    if (argc == 2 && !strcmp(argv[1], "--installer")) {
        StartClientServer();
        backend_startup_complete = true;
        assert(frontend_request("GET_STATUS\n\n").find("7\nrunning\n") != std::string::npos);
        assert(frontend_request("GET_FILTRATION_AUTO_DISABLE\n\n").starts_with("OK\n1\n"));
        assert(frontend_request("GET_WINDOWS_NOTIFICATIONS\n\n").starts_with("OK\n1\n"));
        assert(frontend_request("SET_WEB_INSPECTION\n1\n1\n\n") == "OK\n\n");
        assert(frontend_request("SET_WEB_INSPECTION\n1\n2\n\n").starts_with("ERROR\n"));
        assert(frontend_request("GET_WEB_INSPECTION\n\n") == "OK\n1\n1\n\n");
        assert(frontend_request("SET_WEB_INSPECTION\n1\n0\n\n") == "OK\n\n");
        assert(frontend_request("GET_WEB_INSPECTION\n\n") == "OK\n1\n0\n\n");
        assert(frontend_request("GET_TOKEN\n\n").starts_with("ERROR\n"));
        SignalClientServerShutdown();
        puts("PASS: installer preference commands and command restrictions");
        return 0;
    }
    client::Handle delayed(CreateThread(nullptr, 0, delayed_backend, nullptr, 0, nullptr));
    assert(delayed);
    const auto reply = client::SendBackendCommand("GET_SERVER_PORT", {});
    assert(reply.ok && reply.values.size() == 1 && reply.values[0] == "1984");
    assert(WaitForSingleObject(delayed.get(), 5000) == WAIT_OBJECT_0);
    ready = CreateEvent(NULL, TRUE, FALSE, NULL);
    assert(ready);
    HANDLE thread = CreateThread(NULL, 0, firewall, NULL, 0, NULL);
    assert(thread);
    assert(WaitForSingleObject(ready, 5000) == WAIT_OBJECT_0);
    StartClientServer();

    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
        assert(frontend_request("GET_WHITELIST\n\n") == cases[i].frontend);
    }

    assert(frontend_request("SET_SERVER_PORT\n4\n1984\n\n") == "OK\n\n");
    wchar_t executable[MAX_PATH]{};
    assert(GetModuleFileNameW(nullptr, executable, MAX_PATH));
    auto config = std::filesystem::path(executable).parent_path() / "config" / "config.ini";
    {
        client::Handle locked(CreateFileW(config.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                                          OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
        assert(locked);
        for (auto request : {"SET_SERVER_PORT\n4\n1234\n\n", "SET_USERNAME\n3\nbob\n\n",
                             "SET_FALLBACK_WHITELIST\n1\n0\n\n", "SET_FILTRATION_AUTO_DISABLE\n1\n0\n\n",
                             "SET_NETWORK_AUTO\n1\n0\n\n", "SET_DISCOVERY_ENABLED\n1\n0\n\n"})
            assert(frontend_request(request).starts_with("ERROR\n"));
        assert(frontend_request("GET_SERVER_PORT\n\n") == "OK\n4\n1984\n\n");
    }
    assert(frontend_request("SET_SERVER_PORT\n4\n1234\n\n") == "OK\n\n");
    assert(frontend_request("GET_SERVER_PORT\n\n") == "OK\n4\n1234\n\n");

    auto& monitors = client::process_monitor_control();
    assert(monitors.set_enabled(false));
    auto revision = monitors.revision();
    assert(monitors.publish(revision, false, "a.exe\n!игра.exe"));
    assert(frontend_request("GET_PROCESS_BLACKLIST\n\n") == "OK\n5\na.exe\n13\n!игра.exe\n\n");
    backend_startup_complete = false;
    assert(frontend_request("GET_STATUS\n\n").find("8\nstarting\n") != std::string::npos);
    backend_startup_complete = true;
    assert(frontend_request("GET_STATUS\n\n").ends_with("1\n0\n1\n0\n\n"));

    assert(monitors.publish(revision, true, ""));
    assert(frontend_request("GET_PROCESS_BLACKLIST\n\n") == "OK\n\n");
    assert(frontend_request("GET_STATUS\n\n").ends_with("1\n0\n1\n1\n\n"));

    monitors.disconnect();
    assert(frontend_request("GET_PROCESS_BLACKLIST\n\n").starts_with("ERROR\n"));

    assert(WaitForSingleObject(thread, 5000) == WAIT_OBJECT_0);
    CloseHandle(thread);
    CloseHandle(ready);
    SignalClientServerShutdown();
    puts("PASS: firewall-to-frontend whitelist relay: populated, empty, failed, retry and re-enabled");
    return 0;
}
