/** @file controller_log.h
 * @brief Report supervision failures to the Windows Application log.
 */
#pragma once
#include <windows.h>
#include <cwchar>

/** @brief Record the failing operation and the relevant Windows error or session number. */
inline void controller_warning(const wchar_t* source, const wchar_t* operation, DWORD detail) {
    HANDLE log = RegisterEventSourceW(nullptr, source);
    if (log) {
        wchar_t message[256];
        swprintf(message, 256, L"%ls (%lu)", operation, detail);
        const wchar_t* messages[]{message};
        ReportEventW(log, EVENTLOG_WARNING_TYPE, 0, 1, nullptr, 1, 0, messages, nullptr);
        DeregisterEventSource(log);
    }
}
