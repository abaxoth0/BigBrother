#include "../include/web_flow.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>

static int sent;
static bool dns_valid = true;
static const WebTuple http = {1, 2, 1, 20000, 80}, tls = {1, 2, 1, 20001, 443};
static const char get[] = "GET / HTTP/1.1\r\nHost: one.test\r\n\r\n";

static bool permit(const char* name, bool outer_name, void* unused) {
    assert(!outer_name);
    (void)unused;
    return !name || (dns_valid && strcmp(name, "one.test") == 0);
}

static int replay(HANDLE handle, void* packet, UINT length, WINDIVERT_ADDRESS* addr) {
    (void)handle;
    (void)addr;
    assert(length == 4 && memcmp(packet, "GET ", 4) == 0);
    ++sent;
    return 1;
}

static WebFlowVerdict submit(WebFlows* flows, WebTuple tuple, WINDIVERT_TCPHDR tcp, uint32_t seq,
                             const void* data, size_t length, ULONGLONG now) {
    tcp.SeqNum = htonl(seq);
    WINDIVERT_ADDRESS addr = {0};
    return WebFlowAccept(flows, tuple, &tcp, data, (UINT)length, (void*)data, (UINT)length, &addr, permit,
                         NULL, replay, NULL, now);
}

static const WINDIVERT_TCPHDR syn = {.Syn = 1}, ack = {.Ack = 1}, fin = {.Fin = 1, .Ack = 1};

static void http_requests(WebFlows* flows) {
    const char* tail = get + 4;
    assert(submit(flows, http, ack, 1, "GET ", 4, 42) == WEB_FLOW_DENY);
    assert(submit(flows, http, syn, 99, NULL, 0, 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, 100, get, 4, 42) == WEB_FLOW_HELD);
    assert(submit(flows, http, ack, 100, get, 4, 42) == WEB_FLOW_HELD);
    assert(sent == 0);
    assert(submit(flows, http, ack, 104, tail, strlen(tail), 42) == WEB_FLOW_ALLOW);
    assert(sent == 1);
    dns_valid = false;
    assert(submit(flows, http, ack, 100, get, 4, 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, 99, " GET ", 5, 42) == WEB_FLOW_DENY);
    assert(submit(flows, http, ack, 100 + strlen(get), get, strlen(get), 42) == WEB_FLOW_DENY);
    dns_valid = true;
    assert(submit(flows, http, syn, 55, NULL, 0, 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, 56, get, 4, 42) == WEB_FLOW_HELD);
    WebFlowsReset(flows);
    assert(submit(flows, http, ack, 60, tail, strlen(tail), 42) == WEB_FLOW_DENY);
    assert(sent == 1);
}

static void tls_dns_expiry(WebFlows* flows) {
    // A ClientHello with a single SNI extension for one.test.
    static const uint8_t hello[69] = {22, 3,    1, 0, 64,  1,   0,   0,   60,  3,   3,   [44] = 0,
                                      2,  0x13, 1, 1, 0,   0,   17,  0,   0,   0,   13,  0,
                                      11, 0,    0, 8, 'o', 'n', 'e', '.', 't', 'e', 's', 't'};
    assert(submit(flows, tls, syn, 199, NULL, 0, 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, tls, ack, 200, hello, sizeof(hello), 42) == WEB_FLOW_ALLOW);
    dns_valid = false;
    assert(submit(flows, tls, ack, 200 + sizeof(hello), "data", 4, 45) == WEB_FLOW_ALLOW);
    assert(submit(flows, tls, syn, 299, NULL, 0, 46) == WEB_FLOW_ALLOW);
    assert(submit(flows, tls, ack, 300, hello, sizeof(hello), 46) == WEB_FLOW_DENY);
    dns_valid = true;
}

static void download_and_half_close(WebFlows* flows) {
    uint32_t end = 100 + strlen(get);
    assert(submit(flows, http, syn, 99, NULL, 0, 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, 100, get, strlen(get), 42) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, end, NULL, 0, 500000) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, fin, end, NULL, 0, 800000) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, end + 1, get, strlen(get), 800001) == WEB_FLOW_DENY);
    WINDIVERT_TCPHDR response = {.Ack = 1, .AckNum = htonl(end + 1), .SeqNum = htonl(400)};
    WebFlowObservePeer(flows, http, &response, 900, 1200000);
    assert(submit(flows, http, ack, end + 1, NULL, 0, 1500000) == WEB_FLOW_ALLOW);
    response.SeqNum = htonl(1300);
    response.Fin = 1;
    WebFlowObservePeer(flows, http, &response, 0, 1500001);
    WINDIVERT_TCPHDR final_ack = {.Ack = 1, .AckNum = htonl(1301)};
    assert(submit(flows, http, final_ack, end + 1, NULL, 0, 1500002) == WEB_FLOW_ALLOW);
    assert(submit(flows, http, ack, end + 1, NULL, 0, 1500003) == WEB_FLOW_DENY);
}

int main(void) {
    WebFlows* flows = WebFlowsCreate();
    assert(flows);
    http_requests(flows);
    tls_dns_expiry(flows);
    download_and_half_close(flows);
    WebFlowsDestroy(flows);
    puts("Web flow admission, held packets, DNS expiry, ACK lifetime, half-close and reset passed");
    return 0;
}
