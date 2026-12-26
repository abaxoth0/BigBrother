#include <windows.h>
#include <shellapi.h>
#include "resource.h"
#include "backend_lifetime.h"
#include "worker_identity.h"
#include <cassert>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>

static HANDLE stop_event;

static DWORD WINAPI serve_firewall(void*) {
    while (WaitForSingleObject(stop_event, 0) != WAIT_OBJECT_0) {
        client::Handle pipe(CreateNamedPipeW(L"\\\\.\\pipe\\BigBrother.Firewall", PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT, PIPE_UNLIMITED_INSTANCES, 4096, 4096, 0, nullptr));
        assert(pipe);
        if (!ConnectNamedPipe(pipe.get(), nullptr) && GetLastError() != ERROR_PIPE_CONNECTED) continue;
        char request[4096]{};
        DWORD count;
        if (!ReadFile(pipe.get(), request, sizeof(request) - 1, &count, nullptr)) continue;
        const char* reply = "OK\n";
        if (!strncmp(request, "GET_FILTRATION", 14)) reply = "0\n";
        if (!strncmp(request, "GET_IPV6_BLOCK", 14)) reply = "1\n";
        if (!strncmp(request, "GET_WHITELIST", 13)) reply = "WHITELIST\nexample.com\n";
        WriteFile(pipe.get(), reply, static_cast<DWORD>(strlen(reply)), &count, nullptr);
        FlushFileBuffers(pipe.get());
        DisconnectNamedPipe(pipe.get());
    }
    return 0;
}

static DWORD state(SC_HANDLE service) {
    SERVICE_STATUS status{};
    assert(QueryServiceStatus(service, &status));
    return status.dwCurrentState;
}

static void wait_state(SC_HANDLE service, DWORD expected) {
    auto deadline = GetTickCount64() + 45000;
    while (state(service) != expected && GetTickCount64() < deadline) Sleep(100);
    if (state(service) != expected) {
        fprintf(stderr, "Service state %lu, expected %lu (error %lu)\n", state(service), expected, GetLastError());
        ExitProcess(1);
    }
}

static client::Handle connect_backend() {
    HANDLE raw = INVALID_HANDLE_VALUE;
    auto deadline = GetTickCount64() + 10000;
    do {
        raw = CreateFileW(L"\\\\.\\pipe\\BigBrother.Client.Backend", GENERIC_READ | GENERIC_WRITE,
            0, nullptr, OPEN_EXISTING, 0, nullptr);
        if (raw != INVALID_HANDLE_VALUE) break;
        Sleep(100);
    } while (GetTickCount64() < deadline);
    client::Handle connection(raw);
    assert(connection);
    return connection;
}

static std::string request(const std::string& command) {
    auto connection = connect_backend();
    HANDLE raw = connection.get();
    DWORD count;
    assert(WriteFile(raw, command.data(), static_cast<DWORD>(command.size()), &count, nullptr));
    std::string response;
    char byte;
    while (ReadFile(raw, &byte, 1, &count, nullptr) && count) response += byte;
    return response;
}

static void stop_service(SC_HANDLE service) {
    SERVICE_STATUS status{};
    if (state(service) != SERVICE_STOPPED) assert(ControlService(service, SERVICE_CONTROL_STOP, &status));
    wait_state(service, SERVICE_STOPPED);
}

static DWORD restart_failed_worker(const wchar_t* service) {
    auto first = bb_network_worker(service);
    assert(first);
    client::Handle failed(OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, first));
    assert(failed && TerminateProcess(failed.get(), 1));
    auto recovery = GetTickCount64() + 12000;
    DWORD next = 0;
    do {
        Sleep(100);
        next = bb_network_worker(service);
    } while ((!next || next == first) && GetTickCount64() < recovery);
    assert(next && next != first);
    return next;
}

int main(int argc, char** argv) {
    if (argc == 3 && std::string_view(argv[1]) == "--apply-update") {
        client::Handle done(OpenEventW(SYNCHRONIZE, FALSE, L"Local\\BigBrother.UpdateLifecycle.Done"));
        return done && WaitForSingleObject(done.get(), 60000) == WAIT_OBJECT_0 ? 0 : 1;
    }
    if (argc == 3 && std::string_view(argv[1]) == "--prepare-update") {
        auto approval = request("GET_APPROVED_UPDATE\n\n");
        wchar_t path[MAX_PATH]{};
        assert(GetModuleFileNameW(nullptr, path, MAX_PATH));
        auto directory = std::filesystem::path(path).parent_path();
        { std::ofstream file(directory / "approval.txt"); file << approval; }
        SHELLEXECUTEINFOW launch{};
        launch.cbSize = sizeof(launch);
        launch.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC;
        launch.lpVerb = L"runas";
        launch.lpFile = path;
        launch.lpParameters = L"--apply-update fixture";
        launch.nShow = SW_HIDE;
        assert(ShellExecuteExW(&launch));
        client::Handle runner(launch.hProcess);
        { std::ofstream file(directory / "worker.txt"); file << GetCurrentProcessId() << ' ' << GetProcessId(runner.get()); }
        client::Handle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        bb_watch_backend(stop.get());
        return 0;
    }
    if (argc == 4 && std::string_view(argv[1]) == "--worker") {
        HANDLE ready = (HANDLE)strtoull(argv[2], nullptr, 10);
        stop_event = (HANDLE)strtoull(argv[3], nullptr, 10);
        if (std::filesystem::path(argv[0]).filename() == "BigBrother Web Proxy Worker.exe") {
            assert(SetEvent(ready));
            return WaitForSingleObject(stop_event, INFINITE) == WAIT_OBJECT_0 ? 0 : 1;
        }
        client::Handle listener(CreateThread(nullptr, 0, serve_firewall, nullptr, 0, nullptr));
        assert(listener && SetEvent(ready));
        WaitForSingleObject(stop_event, INFINITE);
        CancelSynchronousIo(listener.get());
        return 0;
    }
    wchar_t executable[MAX_PATH]{};
    assert(GetModuleFileNameW(nullptr, executable, MAX_PATH));
    auto directory = std::filesystem::path(executable).parent_path();
    std::wstring backend_command = L"\"" + (directory / "BigBrother Client Daemon.exe").wstring() + L"\"";
    std::wstring firewall_command = L"\"" + (directory / "BigBrother Firewall.exe").wstring() + L"\"";
    std::wstring proxy_command = L"\"" + (directory / "BigBrother Web Proxy.exe").wstring() + L"\"";
    client::ServiceHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_ALL_ACCESS));
    assert(manager);
    client::ServiceHandle backend(CreateServiceW(manager.get(), L"BigBrother Client", L"Backend lifecycle test",
        SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
        backend_command.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
    assert(backend);
    client::ServiceHandle firewall(CreateServiceW(manager.get(), L"BigBrother Firewall", L"Firewall lifecycle test",
        SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
        firewall_command.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
    assert(firewall);
    client::ServiceHandle proxy(CreateServiceW(manager.get(), L"BigBrother Web Proxy", L"Proxy lifecycle test",
        SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
        proxy_command.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
    assert(proxy && StartServiceW(proxy.get(), 0, nullptr));
    wait_state(proxy.get(), SERVICE_RUNNING);
    auto proxy_worker = restart_failed_worker(L"BigBrother Web Proxy");
    assert(StartServiceW(backend.get(), 0, nullptr));
    wait_state(backend.get(), SERVICE_RUNNING);
    wait_state(firewall.get(), SERVICE_RUNNING);
    assert(request("GET_FIREWALL_REQUESTED\n\n") == "OK\n1\n1\n\n");
    assert(bb_network_worker(L"BigBrother Firewall") != proxy_worker);
    restart_failed_worker(L"BigBrother Firewall");
    assert(request("STOP_FIREWALL\n\n") == "OK\n\n");
    assert(!bb_network_worker(L"BigBrother Firewall"));
    assert(request("GET_FIREWALL_REQUESTED\n\n") == "OK\n1\n0\n\n");
    auto owner = bb_service_pid(L"BigBrother Firewall");
    client::Handle lost(OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, owner));
    assert(lost && TerminateProcess(lost.get(), 1));
    assert(WaitForSingleObject(lost.get(), 5000) == WAIT_OBJECT_0);
    auto recovery = GetTickCount64() + 15000;
    while (GetTickCount64() < recovery) {
        auto replacement = bb_service_pid(L"BigBrother Firewall");
        if (replacement && replacement != owner) break;
        Sleep(100);
    }
    assert(bb_service_pid(L"BigBrother Firewall") && bb_service_pid(L"BigBrother Firewall") != owner);
    assert(!bb_network_worker(L"BigBrother Firewall"));
    assert(request("PING\n\n") == "OK\n\n");
    assert(request("SET_FILTRATION\n1\n1\n\n") == "OK\n\n");
    assert(request("GET_PROCESS_BLACKLIST\n\n").starts_with("ERROR\n"));
    assert(request("GET_PROCESS_BLACKLIST\n1\nx\n\n").starts_with("ERROR\n"));
    auto initial_status = request("GET_STATUS\n\n");
    assert(initial_status.starts_with("OK\n") && initial_status.ends_with("1\n1\n7\nunknown\n\n"));

    for (auto command : {"SET_PROCESS_BLACKLIST_ENABLED\n\n", "SET_PROCESS_BLACKLIST_ENABLED\n1\nx\n\n",
                         "SET_PROCESS_BLACKLIST_ENABLED\n1\n0\n1\n1\n\n"}) {
        assert(request(command).starts_with("ERROR\n"));
    }

    assert(request("SET_PROCESS_BLACKLIST_ENABLED\n1\n0\n\n") == "OK\n\n");
    assert(request("GET_STATUS\n\n").ends_with("1\n0\n7\nunknown\n\n"));
    assert(state(firewall.get()) == SERVICE_RUNNING && !bb_network_worker(L"BigBrother Firewall"));
    assert(request("START_FIREWALL\n\n") == "OK\n\n");
    wait_state(firewall.get(), SERVICE_RUNNING);
    assert(request("STOP_FIREWALL\n\n") == "OK\n\n");
    assert(!bb_network_worker(L"BigBrother Firewall"));
    Sleep(1000);
    assert(state(firewall.get()) == SERVICE_RUNNING && !bb_network_worker(L"BigBrother Firewall"));
    assert(request("RESTART_FIREWALL\n\n") == "OK\n\n");
    wait_state(firewall.get(), SERVICE_RUNNING);
    assert(request("GET_APPROVED_UPDATE\n\n").starts_with("ERROR\n"));
    auto approval_file = directory / "GUI/approval.txt";
    auto worker_file = directory / "GUI/worker.txt";
    std::filesystem::remove(approval_file);
    std::filesystem::remove(worker_file);
    client::Handle done(CreateEventW(nullptr, TRUE, FALSE, L"Local\\BigBrother.UpdateLifecycle.Done"));
    assert(done);
    const std::string metadata = "{\"version\":\"3.0.0\"}";
    assert(request("INSTALL_CLIENT_UPDATE\n" + std::to_string(metadata.size()) + "\n" + metadata + "\n\n") == "OK\n\n");
    auto deadline = GetTickCount64() + 10000;
    while (!std::filesystem::exists(worker_file) && GetTickCount64() < deadline) Sleep(100);
    assert(std::filesystem::exists(worker_file));
    std::ifstream approval_input(approval_file);
    std::string approval((std::istreambuf_iterator<char>(approval_input)), {});
    assert(approval == "OK\n" + std::to_string(metadata.size()) + "\n" + metadata + "\n\n");
    DWORD worker_pid = 0, runner_pid = 0;
    { std::ifstream file(worker_file); file >> worker_pid >> runner_pid; }
    client::Handle runner(OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, runner_pid));
    assert(runner && WaitForSingleObject(runner.get(), 0) == WAIT_TIMEOUT);
    client::Handle worker(OpenProcess(SYNCHRONIZE, FALSE, worker_pid));
    assert(worker && WaitForSingleObject(worker.get(), 0) == WAIT_TIMEOUT);
    assert(request("GET_APPROVED_UPDATE\n\n").starts_with("ERROR\n"));
    {
        auto unfinished = connect_backend();
        DWORD count;
        assert(WriteFile(unfinished.get(), "PING\n", 5, &count, nullptr));
        auto unread = connect_backend();
        std::filesystem::create_directories(directory / "logs");
        { std::ofstream log(directory / "logs/firewall.binlog", std::ios::binary); log << std::string(70000, 'x'); }
        const std::string command = "READ_LOG\n8\nfirewall\n1\n0\n0\n\n\n";
        assert(WriteFile(unread.get(), command.data(), command.size(), &count, nullptr));
        assert(request("PING\n\n") == "OK\n\n");
        auto stopped_at = GetTickCount64();
        stop_service(backend.get());
        assert(GetTickCount64() - stopped_at < 10000);
    }
    wait_state(firewall.get(), SERVICE_STOPPED);
    assert(WaitForSingleObject(worker.get(), 5000) == WAIT_OBJECT_0);
    assert(WaitForSingleObject(runner.get(), 0) == WAIT_TIMEOUT);
    SetEvent(done.get());
    DWORD runner_exit;
    assert(WaitForSingleObject(runner.get(), 5000) == WAIT_OBJECT_0 &&
           GetExitCodeProcess(runner.get(), &runner_exit) && runner_exit == 0);
    const wchar_t* paused[] = {L"--firewall-stopped"};
    assert(StartServiceW(backend.get(), 1, paused));
    wait_state(backend.get(), SERVICE_RUNNING);
    wait_state(firewall.get(), SERVICE_RUNNING);
    assert(request("GET_FIREWALL_REQUESTED\n\n") == "OK\n1\n0\n\n");
    assert(!bb_network_worker(L"BigBrother Firewall"));
    assert(request("GET_STATUS\n\n").ends_with("1\n0\n7\nunknown\n\n"));
    assert(request("SET_PROCESS_BLACKLIST_ENABLED\n1\n1\n\n") == "OK\n\n");
    assert(request("GET_STATUS\n\n").ends_with("1\n1\n7\nunknown\n\n"));
    wait_state(firewall.get(), SERVICE_RUNNING);
    assert(request("STOP_FIREWALL\n\n") == "OK\n\n");
    assert(!bb_network_worker(L"BigBrother Firewall"));
    SERVICE_STATUS_PROCESS before_restart{};
    DWORD restart_bytes;
    assert(QueryServiceStatusEx(backend.get(), SC_STATUS_PROCESS_INFO, reinterpret_cast<BYTE*>(&before_restart), sizeof(before_restart), &restart_bytes));
    client::Handle previous(OpenProcess(SYNCHRONIZE, FALSE, before_restart.dwProcessId));
    assert(request("RESTART_CLIENT\n\n") == "OK\n\n");
    assert(WaitForSingleObject(previous.get(), 45000) == WAIT_OBJECT_0);
    Sleep(1000);
    wait_state(backend.get(), SERVICE_RUNNING);
    wait_state(firewall.get(), SERVICE_RUNNING);
    SERVICE_STATUS_PROCESS status{};
    DWORD bytes;
    assert(QueryServiceStatusEx(backend.get(), SC_STATUS_PROCESS_INFO, reinterpret_cast<BYTE*>(&status), sizeof(status), &bytes));
    client::Handle process(OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, status.dwProcessId));
    assert(process && TerminateProcess(process.get(), 1));
    assert(WaitForSingleObject(process.get(), 10000) == WAIT_OBJECT_0);
    wait_state(firewall.get(), SERVICE_STOPPED);
    wait_state(backend.get(), SERVICE_STOPPED);
    assert(bb_network_worker(L"BigBrother Web Proxy") == proxy_worker);
    client::Handle remaining(OpenProcess(SYNCHRONIZE, FALSE, proxy_worker));
    stop_service(proxy.get());
    assert(remaining && WaitForSingleObject(remaining.get(), 5000) == WAIT_OBJECT_0);
    assert(DeleteService(proxy.get()));
    assert(DeleteService(firewall.get()));
    assert(DeleteService(backend.get()));
    puts("PASS: independent controller lifetimes, worker recovery, paused startup, update approval and crash cascade");
}
