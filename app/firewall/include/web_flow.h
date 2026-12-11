/** @file web_flow.h
 * @brief Bounded inspection of outbound IPv4 web connections in direct filtering mode.
 */
#ifndef BB_WEB_FLOW_H
#define BB_WEB_FLOW_H

#include <winsock2.h>
#include <windivert.h>
#include <stdbool.h>
#include <stdint.h>

typedef struct WebFlows WebFlows;
/** @brief Directional IPv4 endpoints and outbound interface. */
typedef struct {
    uint32_t src, dst, iface;
    uint16_t sport, dport;
} WebTuple;

typedef bool (*WebNameAllowed)(const char* name, void* context);
typedef int (*WebSend)(HANDLE handle, void* packet, UINT length, WINDIVERT_ADDRESS* address);

/** @brief Allocate connection state owned exclusively by the packet thread. */
WebFlows* WebFlowsCreate(void);
/** @brief Release connection state and withheld packets. */
void WebFlowsDestroy(WebFlows* flows);
/** @brief Reset active flows when filtering pauses or inspection is switched off. */
void WebFlowsReset(WebFlows* flows);
/** @brief Retire the verified TLS prefix once the peer acknowledges the whole first flight. */
void WebFlowAcknowledge(WebFlows* flows, WebTuple outbound, uint32_t ack, ULONGLONG now);
/** @brief Inspect a packet. True allows the current packet. Earlier segments are emitted after approval. */
bool WebFlowAccept(WebFlows* flows, WebTuple tuple, const WINDIVERT_TCPHDR* tcp, const void* payload,
                   UINT size, void* packet, UINT length, WINDIVERT_ADDRESS* address, WebNameAllowed allowed,
                   void* context, WebSend send, HANDLE handle, ULONGLONG now);
#endif
