/** @file enforcement_state.h
 * @brief Versioned local desired state. Only the running Control Center publishes policy.
 */
#pragma once

#include "policy_snapshot.h"
#include "windows_handle.h"
#include "pipe_security.h"
#include <optional>

namespace bb {
/** @brief One writer per field. Acknowledgements follow completed worker transitions. */
struct EnforcementState {
    LONG firewall;
    LONG applied;
    PolicySnapshot processes;
    LONG process_revision;
};

/** @brief Private mapping scoped to one Control Center process lifetime. */
class EnforcementChannel {
    std::optional<Handle> mapping_;
    EnforcementState* state_ = nullptr;

public:
    /** @brief Map the registry before advertising SCM readiness, or attach as supervisor. */
    bool open(DWORD backend, bool create) {
        auto name = L"Global\\BigBrother.Enforcement.v1." + std::to_wstring(backend);
        SECURITY_ATTRIBUTES security{};
        if (state_ || !backend || bb_restrict_pipe_security(&security)) {
            return false;
        }
        Handle file(create ? CreateFileMappingW(INVALID_HANDLE_VALUE, &security, PAGE_READWRITE, 0,
                                                sizeof(EnforcementState), name.c_str())
                           : OpenFileMappingW(FILE_MAP_WRITE, FALSE, name.c_str()));
        DWORD error = GetLastError();
        LocalFree(security.lpSecurityDescriptor);
        if (!file || (create && error == ERROR_ALREADY_EXISTS)) {
            return false;
        }
        state_ = static_cast<EnforcementState*>(
            MapViewOfFile(file.get(), FILE_MAP_WRITE, 0, 0, sizeof(EnforcementState)));
        if (!state_) {
            return false;
        }
        mapping_.emplace(std::move(file));
        if (create) {
            InterlockedExchange(&state_->firewall, 1);
        }
        return true;
    }
    /** @brief Borrow the view until shutdown. */
    EnforcementState* get() const {
        return state_;
    }
    /** @brief Release the shared view. */
    ~EnforcementChannel() {
        if (state_) {
            UnmapViewOfFile(state_);
        }
    }
};
}
