/** @file web_flow.c
 * @brief Hold initial web data until an eligible DNS name and its destination agree.
 */
#include "../include/web_flow.h"
#include "../include/web_identity.h"
#include <stdlib.h>
#include <string.h>

#define FLOW_BUCKETS 256
#define FLOW_WAYS 4
#define MAX_HELD_PACKETS 32
#define ESTABLISHED_IDLE_MS 600000

/** @brief Owned copy of one withheld packet and its interface metadata. */
typedef struct HeldPacket {
    struct HeldPacket* next;
    WINDIVERT_ADDRESS address;
    UINT length;
    unsigned char data[];
} HeldPacket;

/** @brief Sequence and pending authority for one outbound tuple. */
typedef struct {
    WebTuple tuple;
    ULONGLONG expires;
    uint32_t start;
    uint32_t local_fin_seq, peer_fin_end;
    bool local_fin, local_fin_acked, peer_fin, peer_fin_acked;
    unsigned char* prefix;
    size_t bytes;
    unsigned count;
    HeldPacket *first, *last;
    bool admitted;
} WebFlow;

/** @brief Bounded table of connection states, accessed by the packet worker. */
struct WebFlows {
    WebFlow buckets[FLOW_BUCKETS][FLOW_WAYS];
};

/** @brief Reinject approved segments in capture order, or discard them if send is null. */
static void release_held(WebFlow* flow, WebSend send, HANDLE handle) {
    while (flow->first) {
        HeldPacket* packet = flow->first;
        flow->first = packet->next;
        if (send) {
            send(handle, packet->data, packet->length, &packet->address);
        }
        free(packet);
    }
    flow->last = NULL;
    flow->count = 0;
}

/** @brief Drop buffered data and mark a connection slot unused. */
static void clear(WebFlow* flow) {
    release_held(flow, NULL, NULL);
    free(flow->prefix);
    *flow = (WebFlow){0};
}

WebFlows* WebFlowsCreate(void) {
    return calloc(1, sizeof(WebFlows));
}

void WebFlowsReset(WebFlows* flows) {
    for (size_t i = 0; i < FLOW_BUCKETS; ++i) {
        for (size_t j = 0; j < FLOW_WAYS; ++j) {
            clear(&flows->buckets[i][j]);
        }
    }
}

void WebFlowsDestroy(WebFlows* flows) {
    if (flows) {
        WebFlowsReset(flows);
    }
    free(flows);
}

/** @brief Match both endpoints and the outgoing interface. */
static bool same(WebTuple a, WebTuple b) {
    return a.src == b.src && a.dst == b.dst && a.iface == b.iface && a.sport == b.sport && a.dport == b.dport;
}

/** @brief Look up a live flow or return a free slot for a new SYN. */
static WebFlow* lookup(WebFlows* flows, WebTuple t, ULONGLONG now, bool create) {
    uint32_t key = (((t.src * 31 + t.dst) * 31 + t.sport) * 31 + t.dport) ^ t.iface;
    WebFlow *bucket = flows->buckets[key % FLOW_BUCKETS], *vacant = NULL;
    for (size_t i = 0; i < FLOW_WAYS; ++i) {
        if (bucket[i].expires <= now) {
            vacant = &bucket[i];
        } else if (same(bucket[i].tuple, t)) {
            return &bucket[i];
        }
    }
    return create ? vacant : NULL;
}

void WebFlowObservePeer(WebFlows* flows, WebTuple outbound, const WINDIVERT_TCPHDR* tcp, UINT size,
                        ULONGLONG now) {
    WebFlow* flow = lookup(flows, outbound, now, false);
    if (!flow) {
        return;
    }
    if (tcp->Rst) {
        clear(flow);
        return;
    }
    if (!flow->admitted) {
        return;
    }
    flow->expires = now + ESTABLISHED_IDLE_MS;
    if (tcp->Fin) {
        flow->peer_fin = true;
        flow->peer_fin_end = ntohl(tcp->SeqNum) + size + 1;
    }
    if (!tcp->Ack) {
        return;
    }
    uint32_t ack = ntohl(tcp->AckNum);
    if (flow->local_fin && (int32_t)(ack - (flow->local_fin_seq + 1)) >= 0) {
        flow->local_fin_acked = true;
        if (flow->peer_fin_acked) {
            clear(flow);
            return;
        }
    }
    if (outbound.dport == 443 && flow->bytes && (int32_t)(ack - (flow->start + (uint32_t)flow->bytes)) >= 0) {
        free(flow->prefix);
        flow->prefix = NULL;
        flow->bytes = 0;
    }
}

/** @brief Keep an admitted tuple until both sides finish or it becomes idle. */
static WebFlowVerdict admit(WebFlow* flow, const WINDIVERT_TCPHDR* tcp, UINT size, ULONGLONG now) {
    flow->expires = now + ESTABLISHED_IDLE_MS;
    if (tcp->Fin && !flow->local_fin) {
        flow->local_fin = true;
        flow->local_fin_seq = ntohl(tcp->SeqNum) + size;
    }
    if (tcp->Ack && flow->peer_fin && (int32_t)(ntohl(tcp->AckNum) - flow->peer_fin_end) >= 0) {
        flow->peer_fin_acked = true;
        if (flow->local_fin_acked) {
            clear(flow);
        }
    }
    return WEB_FLOW_ALLOW;
}

/** @brief Retain the original packet while the authority is incomplete. */
static bool hold(WebFlow* flow, const void* packet, UINT length, const WINDIVERT_ADDRESS* address) {
    if (flow->count >= MAX_HELD_PACKETS || length > WEB_IDENTITY_MAX_BYTES + 128) {
        return false;
    }
    HeldPacket* held = malloc(sizeof(*held) + length);
    if (!held) {
        return false;
    }
    held->address = *address;
    held->length = length;
    held->next = NULL;
    memcpy(held->data, packet, length);
    if (flow->last) {
        flow->last->next = held;
    } else {
        flow->first = held;
    }
    flow->last = held;
    ++flow->count;
    return true;
}

WebFlowVerdict WebFlowAccept(WebFlows* flows, WebTuple tuple, const WINDIVERT_TCPHDR* tcp,
                             const void* payload, UINT size, void* packet, UINT length,
                             WINDIVERT_ADDRESS* address, WebNameAllowed allowed, void* context, WebSend send,
                             HANDLE handle, ULONGLONG now) {
    uint32_t seq = ntohl(tcp->SeqNum);
    bool opening = tcp->Syn && !tcp->Ack;
    WebFlow* flow = lookup(flows, tuple, now, opening);
    if (!flow) {
        return WEB_FLOW_DENY;
    }
    if (opening) {
        clear(flow);
        if (size || !allowed(NULL, false, context)) {
            return WEB_FLOW_DENY;
        }
        flow->tuple = tuple;
        flow->start = seq + 1;
        flow->expires = now + 15000;
        return WEB_FLOW_ALLOW;
    }
    if (!size) {
        if (tcp->Rst || (tcp->Fin && !flow->admitted)) {
            clear(flow);
        } else if (flow->admitted && (tcp->Ack || tcp->Fin)) {
            return admit(flow, tcp, 0, now);
        }
        return WEB_FLOW_ALLOW;
    }
    if (tcp->Syn || tcp->Rst || (flow->local_fin && (int32_t)(seq + size - flow->local_fin_seq) > 0)) {
        return WEB_FLOW_DENY;
    }
    uint32_t offset = seq - flow->start;
    if (flow->admitted) {
        if (flow->bytes && offset > UINT32_MAX - (size - 1)) {
            return WEB_FLOW_DENY;
        }
        if (offset < flow->bytes) {
            size_t overlap = flow->bytes - offset;
            if (memcmp(flow->prefix + offset, payload, overlap < size ? overlap : size)) {
                return WEB_FLOW_DENY;
            }
            if (size <= overlap) {
                return admit(flow, tcp, size, now);
            }
            if (tuple.dport == 80) {
                return WEB_FLOW_DENY;
            }
        }
        if (tuple.dport == 443) {
            return admit(flow, tcp, size, now);
        }
        if (offset != flow->bytes) {
            return WEB_FLOW_DENY;
        }
        flow->start = seq;
        flow->bytes = 0;
        flow->admitted = false;
        offset = 0;
    }
    if (offset != flow->bytes) {
        if (flow->first && offset < flow->bytes && size <= flow->bytes - offset &&
            !memcmp(flow->prefix + offset, payload, size)) {
            return WEB_FLOW_HELD;
        }
        return WEB_FLOW_DENY;
    }
    if (size > WEB_IDENTITY_MAX_BYTES - flow->bytes) {
        clear(flow);
        return WEB_FLOW_DENY;
    }
    unsigned char* prefix = realloc(flow->prefix, flow->bytes + size);
    if (!prefix) {
        clear(flow);
        return WEB_FLOW_DENY;
    }
    flow->prefix = prefix;
    memcpy(prefix + flow->bytes, payload, size);
    flow->bytes += size;
    char name[254] = {0};
    WebIdentityResult result = tuple.dport == 443
                                   ? WebIdentityParseTls(prefix, flow->bytes, name)
                                   : WebIdentityParseHttp(prefix, flow->bytes, tuple.dport, name);
    if (result == WEB_IDENTITY_MORE && !tcp->Fin && hold(flow, packet, length, address)) {
        return WEB_FLOW_HELD;
    }
    bool outer_name = result == WEB_IDENTITY_OUTER_NAME;
    if ((result != WEB_IDENTITY_FOUND && !outer_name) || !allowed(name, outer_name, context)) {
        clear(flow);
        return WEB_FLOW_DENY;
    }
    flow->admitted = true;
    release_held(flow, send, handle);
    return admit(flow, tcp, size, now);
}
