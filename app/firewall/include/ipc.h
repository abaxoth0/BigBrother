/**
 * @file ipc.h
 * @brief Named pipe IPC server for BigBrother daemon.
 */

#ifndef IPC_H
#define IPC_H

#include <stdint.h>
#include <stdbool.h>
#include <windows.h>

#define IPC_PIPE_NAME "BigBrother.Firewall"
#define IPC_BUFFER_SIZE 4096
// Soft cap for an individual IPC message (e.g. a full whitelist dump). Named
// pipes in message mode limit a single message by the pipe's buffer size, so
// keep this generous (16 MB) and in sync with DAEMON_MAX_MESSAGE_SIZE.
#define IPC_MAX_MESSAGE_SIZE (16 * 1024 * 1024)

/**
 * @brief Start the bounded worker pool and create its named pipes before returning.
 *
 * @param stop_event Borrowed service stop event, kept valid until IpcStop returns.
 * @return 0 on success, -1 on failure.
 */
int IpcStart(HANDLE stop_event);

/** @brief Signal shutdown, cancel pipe I/O, join all workers and release their pipes. */
DWORD IpcStop(void);

/**
 * @brief Reload the whitelist.
 *
 * @return 0 on success, error code on failure.
 */
int IpcReloadWhitelist(void);

/**
 * @brief Set the whitelist from a string.
 *
 * @param data Whitelist data (domains one per line).
 * @param size Size of data in bytes.
 *
 * @return 0 on success, error code on failure.
 */
int IpcSetWhitelist(const char* data, size_t size);

#endif // IPC_H
