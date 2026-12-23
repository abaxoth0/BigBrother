/**
 * @file process_monitors.h
 * @brief Desktop monitor supervision for one authenticated server subscription.
 */

#pragma once

#include "enforcement_state.h"
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>

namespace client {

/** @brief Control Center publisher for the current service lifetime. */
bb::EnforcementChannel& enforcement_channel();

/** @brief Device preference and the latest confirmed server switch and normalized rules for this subscription. */
struct ProcessBlacklistState {
    bool local_enabled = true;
    std::optional<bool> server_enabled;
    std::string rules;
};

/** @brief Coordinate local preference changes with the authenticated subscription. */
class ProcessMonitorControl {
    std::mutex mutex_;
    ProcessBlacklistState state_;
    std::uint64_t revision_ = 0;

public:
    /** @brief Read the saved device preference. Existing installations default to enabled. */
    ProcessMonitorControl();

    /** @brief Persist the preference and release current jobs before acknowledging a change. */
    bool set_enabled(bool enabled);

    /** @brief Copy a consistent snapshot for the client frontend. An unknown server switch has no readable list. */
    ProcessBlacklistState state();

    /** @brief Return the current request revision, including while local enforcement is paused. */
    std::uint64_t revision();

    /** @brief Retain a current authenticated snapshot and forward rules when both switches are enabled. */
    bool publish(std::uint64_t revision, std::optional<bool> server_enabled, std::string_view payload);

    /** @brief Clear the subscription's cached policy, close its jobs and invalidate outstanding requests. */
    void disconnect();
};

/** @brief Return the policy publisher shared by the subscription thread and local IPC handlers. */
ProcessMonitorControl& process_monitor_control();

}
