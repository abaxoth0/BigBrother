/** @file controller.cpp
 * @brief Windows subsystem service. The registered image is stable across in-place upgrades.
 */
#define _WIN32_WINNT 0x0A00
#include "enforcement_state.h"
#include "worker_identity.h"
#include "version.h"
#include "controller_log.h"
#include <filesystem>
#include <vector>
#include <algorithm>
#include <cstdio>
#ifndef BB_INFRASTRUCTURE
#include "session_workers.h"
#include <thread>
#endif

namespace {
using bb::Handle;
#ifdef BB_INFRASTRUCTURE
constexpr wchar_t service[] = L"BigBrother Web Proxy";
constexpr wchar_t image[] = L"BigBrother Web Proxy Worker.exe";
#else
constexpr wchar_t service[] = L"BigBrother Firewall";
constexpr wchar_t image[] = L"BigBrother Firewall Worker.exe";
#endif
HANDLE shutdown_event;
SERVICE_STATUS_HANDLE registration;

/** @brief Resolve only the fixed sibling worker in the installation directory. */
std::wstring worker_path() {
    wchar_t path[MAX_PATH]{};
    DWORD length = GetModuleFileNameW(nullptr, path, MAX_PATH);
    if (!length || length >= MAX_PATH) {
        return {};
    }
    return (std::filesystem::path(path).parent_path() / image).wstring();
}

/** @brief The controller holds the only long-lived reference to its network job. */
Handle network_job() {
    wchar_t name[80];
    bb_job_name(name, GetCurrentProcessId());
    SECURITY_ATTRIBUTES security{};
    if (bb_restrict_pipe_security(&security)) {
        return Handle();
    }
    Handle job(CreateJobObjectW(&security, name));
    DWORD error = GetLastError();
    LocalFree(security.lpSecurityDescriptor);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags =
        JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
    limits.BasicLimitInformation.ActiveProcessLimit = 1;
    if (!job || error == ERROR_ALREADY_EXISTS ||
        !SetInformationJobObject(job.get(), JobObjectExtendedLimitInformation, &limits, sizeof(limits))) {
        return Handle();
    }
    return job;
}

/** @brief Keep stop and readiness events private to one child generation. */
class Worker {
    SECURITY_ATTRIBUTES security_{sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE};
    Handle ready_{CreateEventW(&security_, TRUE, FALSE, nullptr)};
    Handle stop_{CreateEventW(&security_, TRUE, FALSE, nullptr)};
    std::optional<Handle> process_;

public:
    /** @brief Start the worker in its job with only two inherited event handles. */
    bool start(HANDLE job) {
        auto path = worker_path();
        if (!ready_ || !stop_ || path.empty()) {
            return false;
        }
        HANDLE events[]{ready_.get(), stop_.get()};
        std::wstring command = L"\"" + path + L"\" --worker " +
                               std::to_wstring(reinterpret_cast<uintptr_t>(ready_.get())) + L" " +
                               std::to_wstring(reinterpret_cast<uintptr_t>(stop_.get()));
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        SIZE_T bytes = 0;
        InitializeProcThreadAttributeList(nullptr, 2, 0, &bytes);
        std::vector<BYTE> storage(bytes);
        startup.lpAttributeList = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
        if (!InitializeProcThreadAttributeList(startup.lpAttributeList, 2, 0, &bytes)) {
            return false;
        }
        PROCESS_INFORMATION process{};
        bool ok = UpdateProcThreadAttribute(startup.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                                            events, sizeof(events), nullptr, nullptr) &&
                  UpdateProcThreadAttribute(startup.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &job,
                                            sizeof(job), nullptr, nullptr) &&
                  CreateProcessW(path.c_str(), command.data(), nullptr, nullptr, TRUE,
                                 EXTENDED_STARTUPINFO_PRESENT | DETACHED_PROCESS, nullptr, nullptr,
                                 &startup.StartupInfo, &process);
        DeleteProcThreadAttributeList(startup.lpAttributeList);
        if (!ok) {
            return false;
        }
        Handle thread(process.hThread);
        process_.emplace(process.hProcess);
        HANDLE wait[]{shutdown_event, process.hProcess, ready_.get()};
        return WaitForMultipleObjects(3, wait, FALSE, 10000) == WAIT_OBJECT_0 + 2;
    }

    /** @brief A process exit invalidates the last acknowledgement. */
    bool alive() const {
        return process_ && WaitForSingleObject(process_->get(), 0) == WAIT_TIMEOUT;
    }

    /** @brief Request an orderly stop and bound the wait for a wedged worker. */
    ~Worker() {
        if (!process_) {
            return;
        }
        SetEvent(stop_.get());
        if (WaitForSingleObject(process_->get(), 5000) == WAIT_TIMEOUT) {
            TerminateProcess(process_->get(), ERROR_TIMEOUT);
            WaitForSingleObject(process_->get(), 2000);
        }
    }
};

/** @brief Publish controller readiness independently from a manually paused firewall. */
void report(DWORD state, DWORD error = NO_ERROR) {
    SERVICE_STATUS status{};
    status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    status.dwCurrentState = state;
    status.dwWin32ExitCode = error;
    if (state == SERVICE_RUNNING) {
        status.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
    }
    if (state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING) {
        status.dwWaitHint = 20000;
    }
    SetServiceStatus(registration, &status);
}

/** @brief Wake the single owner of all child handles. */
void WINAPI control(DWORD code) {
    if (code == SERVICE_CONTROL_STOP || code == SERVICE_CONTROL_SHUTDOWN) {
        SetEvent(shutdown_event);
    }
}

#ifndef BB_INFRASTRUCTURE
/** @brief Revoke desktop policy even while a packet worker is starting or draining. */
void supervise_sessions(std::stop_token stop, HANDLE backend, DWORD owner, bb::EnforcementState& state) {
    client::ProcessMonitors sessions;
    uint32_t revision = 0;
    std::string rules;
    ULONGLONG refresh = 0;
    do {
        if (WaitForSingleObject(backend, 0) != WAIT_TIMEOUT ||
            bb_service_pid(L"BigBrother Client") != owner) {
            SetEvent(shutdown_event);
            break;
        }
        auto now = GetTickCount64();
        auto next = revision;
        if (state.processes.read(next, rules) && sessions.publish(rules)) {
            revision = next;
            InterlockedExchange(&state.process_revision, static_cast<LONG>(revision));
            refresh = 0;
        }
        if (now >= refresh) {
            sessions.refresh();
            refresh = now + 2000;
        }
    } while (!stop.stop_requested() && WaitForSingleObject(shutdown_event, 100) == WAIT_TIMEOUT);
}
#endif

/** @brief Reconcile desired snapshots and restart failed children with bounded backoff. */
DWORD supervise() {
    Handle job = network_job();
    if (!job) {
        return ERROR_OPEN_FAILED;
    }
#ifndef BB_INFRASTRUCTURE
    DWORD owner = bb_service_pid(L"BigBrother Client");
    Handle backend(OpenProcess(SYNCHRONIZE, FALSE, owner));
    bb::EnforcementChannel channel;
    if (!backend || !channel.open(owner, false) || bb_service_pid(L"BigBrother Client") != owner) {
        return ERROR_SERVICE_NOT_ACTIVE;
    }
    auto& state = *channel.get();
    std::jthread sessions(supervise_sessions, backend.get(), owner, std::ref(state));
    InterlockedExchange(&state.applied, 0);
#endif
    std::optional<Worker> worker;
    ULONGLONG retry = 0, launched = 0;
    DWORD delay = 500;
    bool running = false;
    do {
        auto now = GetTickCount64();
        bool enabled = true;
#ifndef BB_INFRASTRUCTURE
        enabled = InterlockedCompareExchange(&state.firewall, 0, 0) != 0;
#endif
        if (worker && (!enabled || !worker->alive())) {
            worker.reset();
            if (enabled) {
                controller_warning(service, L"Network worker exited, retry delay in milliseconds", delay);
                if (now - launched >= 30000) {
                    delay = 500;
                }
                retry = now + delay;
                delay = std::min<DWORD>(delay * 2, 30000);
            }
        }
        if (!enabled) {
            retry = 0;
        }
        if (enabled && !worker && now >= retry) {
            launched = now;
            if (!worker.emplace().start(job.get())) {
                worker.reset();
                if (WaitForSingleObject(shutdown_event, 0) == WAIT_OBJECT_0) {
                    break;
                }
                controller_warning(service, L"Network worker failed to start, retry delay in milliseconds",
                                   delay);
#ifdef BB_INFRASTRUCTURE
                if (!running) {
                    return ERROR_SERVICE_NOT_ACTIVE;
                }
#endif
                retry = GetTickCount64() + delay;
                delay = std::min<DWORD>(delay * 2, 30000);
            }
        }
#ifndef BB_INFRASTRUCTURE
        InterlockedExchange(&state.applied, worker ? 1 : 0);
#endif
        if (!running) {
            report(SERVICE_RUNNING);
            running = true;
        }
    } while (WaitForSingleObject(shutdown_event, 100) == WAIT_TIMEOUT);
    report(SERVICE_STOP_PENDING);
    return NO_ERROR;
}

/** @brief Own the controller until all supervised processes have drained. */
void WINAPI service_main(DWORD, LPWSTR*) {
    Handle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    shutdown_event = stop.get();
    registration = RegisterServiceCtrlHandlerW(service, control);
    if (!registration) {
        return;
    }
    report(SERVICE_START_PENDING);
    DWORD result = stop ? supervise() : ERROR_OPEN_FAILED;
    report(SERVICE_STOPPED, result);
}
}

/** @brief Preserve the installed service entry points and proxy setup verbs. */
int main(int argc, char** argv) {
    if (argc == 2 && !strcmp(argv[1], "--version")) {
        printf("%ls %s\n", service, BB_VERSION);
        return 0;
    }
#ifdef BB_INFRASTRUCTURE
    if (argc == 2 && (!strcmp(argv[1], "--enable") || !strcmp(argv[1], "--disable"))) {
        auto path = worker_path();
        auto args = L"\"" + path + (!strcmp(argv[1], "--enable") ? L"\" --enable" : L"\" --disable");
        PROCESS_INFORMATION process{};
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        if (path.empty() || !CreateProcessW(path.c_str(), args.data(), nullptr, nullptr, FALSE,
                                            CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process)) {
            return 1;
        }
        Handle child(process.hProcess), thread(process.hThread);
        DWORD result;
        return WaitForSingleObject(child.get(), INFINITE) == WAIT_OBJECT_0 &&
                       GetExitCodeProcess(child.get(), &result)
                   ? static_cast<int>(result)
                   : 1;
    }
#endif
    SERVICE_TABLE_ENTRYW table[] = {{const_cast<wchar_t*>(service), service_main}, {nullptr, nullptr}};
    return argc == 1 && StartServiceCtrlDispatcherW(table) ? 0 : 1;
}
