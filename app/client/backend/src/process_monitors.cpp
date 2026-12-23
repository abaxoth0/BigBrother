/** @file process_monitors.cpp
 * @brief Publish the effective process policy to Enforcement.
 */
#include "process_monitors.h"
#include "ipc_daemon.h"
#include "ipc_client.h"
#include "enforcement_state.h"

namespace client {

/** @brief Registry lifetime matches the Control Center service process. */
bb::EnforcementChannel& enforcement_channel() {
    static bb::EnforcementChannel channel;
    return channel;
}

/** @brief A revocation must reach the supervisor before reporting completion. */
static bool publish_policy(std::string_view payload) {
    auto* state = enforcement_channel().get();
    if (!state) {
        return true;
    }
    if (!state->processes.publish(payload)) {
        return false;
    }
    if (!payload.empty()) {
        return true;
    }
    const auto deadline = GetTickCount64() + 2000;
    while (static_cast<unsigned>(InterlockedCompareExchange(&state->process_revision, 0, 0)) !=
           state->processes.revision) {
        if (GetTickCount64() >= deadline) {
            return false;
        }
        Sleep(10);
    }
    return true;
}

ProcessMonitorControl::ProcessMonitorControl() {
    char preference[8]{};
    ini_get_string("process_monitor", "enabled", preference, sizeof(preference));
    state_.local_enabled = std::string_view(preference) != "0";
}

bool ProcessMonitorControl::set_enabled(bool enabled) {
    std::lock_guard guard(mutex_);

    if (enabled == state_.local_enabled) {
        return enabled || publish_policy({});
    }

    if (ini_set_string("process_monitor", "enabled", enabled ? "1" : "0") != 0) {
        return false;
    }

    state_.local_enabled = enabled;
    ++revision_;
    return publish_policy({});
}

ProcessBlacklistState ProcessMonitorControl::state() {
    std::lock_guard guard(mutex_);
    return state_;
}

std::uint64_t ProcessMonitorControl::revision() {
    std::lock_guard guard(mutex_);
    return revision_;
}

bool ProcessMonitorControl::publish(std::uint64_t revision, std::optional<bool> server_enabled,
                                    std::string_view payload) {
    std::lock_guard guard(mutex_);

    if (revision != revision_ || payload.size() > bb::PolicySnapshot::capacity ||
        (!server_enabled.has_value() && !payload.empty())) {
        return false;
    }

    if (state_.server_enabled != server_enabled || state_.rules != payload) {
        state_.server_enabled = server_enabled;
        state_.rules = payload;
        NotifyStateChanged();
    }

    return publish_policy(state_.local_enabled && server_enabled.value_or(false) ? payload
                                                                                 : std::string_view{});
}

void ProcessMonitorControl::disconnect() {
    std::lock_guard guard(mutex_);
    publish_policy({});
    ++revision_;

    if (state_.server_enabled.has_value()) {
        state_.server_enabled.reset();
        state_.rules.clear();
        NotifyStateChanged();
    }
}

ProcessMonitorControl& process_monitor_control() {
    static ProcessMonitorControl control;
    return control;
}

}
