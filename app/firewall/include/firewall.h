/**
 * @file firewall.h
 * @brief Firewall policy state and file loading.
 */

#ifndef FIREWALL_H
#define FIREWALL_H

#include "allowlist.h"
#include <windows.h>

extern Whitelist g_Whitelist;
extern Whitelist g_Blacklist;
extern IpAllowlist g_IpAllowlist;
extern IpAllowlist g_IpBlocklist;
extern HANDLE g_ServiceStopEvent;
extern SRWLOCK g_AllowlistLock;
extern volatile int g_FiltrationEnabled;
extern volatile LONG g_BlockIpv6;
extern volatile LONG g_FilterEpoch;

/**
 * @brief Load a file into the active policy; NULL selects the configured default path.
 * Call during startup or while holding the exclusive allowlist lock. An unreadable
 * file preserves the active rules and caches.
 * @return STATUS_OK or STATUS_FAILED_TO_READ_WHITELIST on read/parse/allocation failure.
 */
int LoadWhiteList(char* path);
/** @brief Import cached answers immediately and schedule resolver lookups for cold exact-name rules. */
void PreResolveWhitelist(void);

#endif
