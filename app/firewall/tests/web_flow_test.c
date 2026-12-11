#include "../include/web_flow.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>

static int sent;
static const char* permitted = "one.test";

static bool permit(const char* name, void* unused) {
    (void)unused;
    return !name || strcmp(name, permitted) == 0;
}

static int replay(HANDLE handle, void* packet, UINT length, WINDIVERT_ADDRESS* addr) {
    (void)handle;
    (void)addr;
    assert(length == 4 && memcmp(packet, "GET ", 4) == 0);
    ++sent;
    return 1;
}

static bool submit(WebFlows* flows, uint32_t seq, bool syn, const char* data) {
    WINDIVERT_TCPHDR tcp = {0};
    tcp.SeqNum = htonl(seq);
    tcp.Syn = syn;
    WINDIVERT_ADDRESS address = {0};
    WebTuple tuple = {1, 2, 1, 20000, 80};
    return WebFlowAccept(flows, tuple, &tcp, data, (UINT)strlen(data), (void*)data, (UINT)strlen(data),
                         &address, permit, NULL, replay, NULL, 42);
}

int main(void) {
    WebFlows* flows = WebFlowsCreate();
    assert(flows);
    assert(!submit(flows, 1, false, "GET "));
    assert(submit(flows, 99, true, ""));
    assert(!submit(flows, 100, false, "GET "));
    assert(!submit(flows, 100, false, "GET "));
    const char* tail = "/ HTTP/1.1\r\nHost: one.test\r\n\r\n";
    assert(submit(flows, 104, false, tail));
    assert(sent == 1);
    assert(submit(flows, 100, false, "GET "));
    assert(!submit(flows, 99, false, " GET "));
    assert(!submit(flows, 104 + (uint32_t)strlen(tail), false, "GET / HTTP/1.1\r\nHost: other.test\r\n\r\n"));
    assert(submit(flows, 55, true, ""));
    assert(!submit(flows, 56, false, "GET "));
    WebFlowsReset(flows);
    assert(!submit(flows, 60, false, tail));
    assert(sent == 1);
    WebFlowsDestroy(flows);
    puts("Web flow admission, segmented headers, retransmission, keep-alive and reset passed");
    return 0;
}
