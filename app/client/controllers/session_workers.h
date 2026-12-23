/** @file session_workers.h
 * @brief Ownership of desktop workers in the Enforcement controller.
 */
#pragma once
#include "policy_snapshot.h"
#include "windows_handle.h"
#include <map>
#include <optional>
#include <set>

namespace client {
using bb::Handle;

/** @brief Keep one live worker per active session after a successful Windows session enumeration. */
template <typename Worker, typename Alive, typename Start>
void reconcile_session_workers(std::map<DWORD, Worker>& workers, const std::set<DWORD>& active, Alive alive,
                               Start start) {
    std::erase_if(workers,
                  [&](const auto& entry) { return !active.contains(entry.first) || !alive(entry.second); });
    for (DWORD id : active) {
        if (!workers.contains(id)) {
            if (auto worker = start(id)) {
                workers.emplace(id, std::move(*worker));
            }
        }
    }
}

/** @brief Owns a separate kill-on-close job for each active desktop session. */
class ProcessMonitors {
    std::wstring channel_;
    std::optional<Handle> mapping_;
    bb::PolicyView<bb::PolicySnapshot> view_;
    std::string last_payload_;

    /** @brief Create a subscription-scoped mapping readable by interactive users. */
    bool open_channel();

    /** @brief Process and owning job for a single user session. */
    struct Worker {
        Handle process;
        Handle job;
    };
    std::map<DWORD, Worker> children_;

public:
    /** @brief Forward opaque server text to current and future instances in this subscription. */
    bool publish(std::string_view payload);

    /** @brief Launch missing workers for active sessions. Called only by the supervisor. */
    void refresh();
};

}
