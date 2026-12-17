/** @file web_flow.h
 * @brief Bounded inspection of outbound web connections in direct filtering mode.
 */
#ifndef BB_WEB_FLOW_H
#define BB_WEB_FLOW_H

#include <winsock2.h>
#include <windivert.h>
#include <stdbool.h>
#include <stdint.h>
#include "ip_address.h"

typedef struct WebFlows WebFlows;
/** @brief Directional endpoints and outbound interface. */
typedef struct {
    IpAddress src, dst;
    uint32_t iface;
    uint16_t sport, dport;
} WebTuple;

/** @brief Packet disposition after inspecting an outbound segment. */
typedef enum { WEB_FLOW_DENY, WEB_FLOW_ALLOW, WEB_FLOW_HELD } WebFlowVerdict;

typedef bool (*WebNameAllowed)(const char* name, bool outer_name, void* context);
typedef bool (*DnsFrameAllowed)(const uint8_t* message, size_t length, void* context);
typedef int (*WebSend)(HANDLE handle, void* packet, UINT length, WINDIVERT_ADDRESS* address);

/** @brief Allocate connection state owned exclusively by the packet thread. */
WebFlows* WebFlowsCreate(void);
/** @brief Release connection state and withheld packets. */
void WebFlowsDestroy(WebFlows* flows);
/** @brief Reset active flows when filtering pauses or inspection is switched off. */
void WebFlowsReset(WebFlows* flows);
/** @brief Track inbound activity, acknowledged TLS prefixes, and TCP closure. */
void WebFlowObservePeer(WebFlows* flows, WebTuple outbound, const WINDIVERT_TCPHDR* tcp, UINT size,
                        ULONGLONG now);
/** @brief Inspect an outbound packet. HELD means this flow owns it pending a complete authority. */
WebFlowVerdict WebFlowAccept(WebFlows* flows, WebTuple tuple, const WINDIVERT_TCPHDR* tcp,
                             const void* payload, UINT size, void* packet, UINT length,
                             WINDIVERT_ADDRESS* address, WebNameAllowed allowed, void* context, WebSend send,
                             HANDLE handle, ULONGLONG now);
/** @brief Require complete length-prefixed messages before releasing TCP resolver data in either direction. */
WebFlowVerdict WebFlowDns(WebFlows* flows, WebTuple tuple, const WINDIVERT_TCPHDR* tcp, const void* payload,
                          UINT size, void* packet, UINT length, WINDIVERT_ADDRESS* address,
                          DnsFrameAllowed check, void* context, WebSend send, HANDLE handle, ULONGLONG now);
#endif
