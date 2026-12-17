/** @file service_identity.h
 * @brief Process identification for installed services.
 */
#ifndef BB_SERVICE_IDENTITY_H
#define BB_SERVICE_IDENTITY_H
#include <windows.h>
#include <winsvc.h>

/** @brief Return the current SCM process ID for a running own-process service. */
static inline DWORD bb_service_pid(const wchar_t* name) {
    SC_HANDLE manager = OpenSCManagerW(NULL, NULL, SC_MANAGER_CONNECT);
    if (!manager) {
        return 0;
    }
    SC_HANDLE service = OpenServiceW(manager, name, SERVICE_QUERY_STATUS);
    SERVICE_STATUS_PROCESS status;
    DWORD size, pid = 0;
    if (service &&
        QueryServiceStatusEx(service, SC_STATUS_PROCESS_INFO, (BYTE*)&status, sizeof(status), &size) &&
        status.dwServiceType == SERVICE_WIN32_OWN_PROCESS && status.dwCurrentState == SERVICE_RUNNING) {
        pid = status.dwProcessId;
    }
    if (service) {
        CloseServiceHandle(service);
    }
    CloseServiceHandle(manager);
    return pid;
}
#endif
