#include "../include/web_identity.h"

#include <assert.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>

typedef struct {
    uint8_t bytes[1024];
    size_t size;
} Buffer;

static void append(Buffer* b, const void* value, size_t count) {
    assert(b->size + count <= sizeof(b->bytes));
    memcpy(b->bytes + b->size, value, count);
    b->size += count;
}

static void put16(Buffer* b, unsigned value) {
    uint8_t packed[] = {(uint8_t)(value >> 8), (uint8_t)value};
    append(b, packed, sizeof(packed));
}

static Buffer client_hello(const char* server_name, bool encrypted) {
    Buffer extensions = {0};
    if (server_name) {
        size_t n = strlen(server_name);
        put16(&extensions, 0);
        put16(&extensions, (unsigned)n + 5);
        put16(&extensions, (unsigned)n + 3);
        append(&extensions, (uint8_t[]){0}, 1);
        put16(&extensions, (unsigned)n);
        append(&extensions, server_name, n);
    }
    if (encrypted) {
        put16(&extensions, 0xfe0d);
        put16(&extensions, 58);
        append(&extensions, (uint8_t[]){0, 0, 1, 0, 1, 42}, 6);
        put16(&extensions, 32);
        append(&extensions, (uint8_t[32]){1}, 32);
        put16(&extensions, 16);
        append(&extensions, (uint8_t[16]){2}, 16);
    }
    Buffer hello = {0};
    size_t body = 43 + extensions.size;
    append(&hello, (uint8_t[]){1, 0}, 2);
    put16(&hello, (unsigned)body);
    put16(&hello, 0x0303);
    append(&hello, (uint8_t[32]){0}, 32);
    append(&hello, (uint8_t[]){0, 0, 2, 0x13, 1, 1, 0}, 7);
    put16(&hello, (unsigned)extensions.size);
    append(&hello, extensions.bytes, extensions.size);
    assert(hello.size == body + 4);
    return hello;
}

static void record(Buffer* wire, const uint8_t* bytes, size_t size) {
    append(wire, (uint8_t[]){22, 3, 1}, 3);
    put16(wire, (unsigned)size);
    append(wire, bytes, size);
}

static void check_tls(const char* name, bool encrypted, WebIdentityResult expected) {
    char host[WEB_IDENTITY_HOST_SIZE];
    Buffer hello = client_hello(name, encrypted);
    for (size_t split = 1; split <= hello.size; ++split) {
        Buffer wire = {0};
        record(&wire, hello.bytes, split);
        if (split < hello.size) {
            record(&wire, hello.bytes + split, hello.size - split);
        }
        for (size_t n = 0; n < wire.size; ++n) {
            assert(WebIdentityParseTls(wire.bytes, n, host) == WEB_IDENTITY_MORE);
            assert(!*host);
        }
        assert(WebIdentityParseTls(wire.bytes, wire.size, host) == expected);
        if (expected == WEB_IDENTITY_FOUND || expected == WEB_IDENTITY_OUTER_NAME) {
            assert(!strcmp(host, "courses.example"));
        } else {
            assert(!*host);
        }
    }
}

static void malformed_ech(void) {
    char host[WEB_IDENTITY_HOST_SIZE];
    Buffer hello = client_hello("courses.example", true);
    size_t outer = hello.size - 58;
    for (unsigned i = 0; i < 3; ++i) {
        Buffer bad = hello, wire = {0};
        if (i == 0) {
            bad.bytes[outer] = 1;
        }
        if (i == 1) {
            bad.bytes[outer + 7] = 0;
        }
        if (i == 2) {
            bad.bytes[outer + 41] = 17;
        }
        record(&wire, bad.bytes, bad.size);
        assert(WebIdentityParseTls(wire.bytes, wire.size, host) == WEB_IDENTITY_INVALID);
        assert(!host[0]);
    }
}

static void check_http(const char* data, unsigned port, WebIdentityResult expected, const char* name) {
    char host[WEB_IDENTITY_HOST_SIZE];
    size_t n = strlen(data);
    if (expected == WEB_IDENTITY_FOUND) {
        for (size_t i = 0; i < n; ++i) {
            assert(WebIdentityParseHttp((const uint8_t*)data, i, (uint16_t)port, host) == WEB_IDENTITY_MORE);
            assert(!*host);
        }
    }
    assert(WebIdentityParseHttp((const uint8_t*)data, n, (uint16_t)port, host) == expected);
    assert(!strcmp(host, name ? name : ""));
}

int main(void) {
    check_tls("Courses.Example", false, WEB_IDENTITY_FOUND);
    check_tls(NULL, false, WEB_IDENTITY_UNKNOWN);
    check_tls("Courses.Example", true, WEB_IDENTITY_OUTER_NAME);
    check_tls(NULL, true, WEB_IDENTITY_UNKNOWN);
    malformed_ech();
    check_tls("192.0.2.1", false, WEB_IDENTITY_INVALID);
    check_tls("bad name", false, WEB_IDENTITY_INVALID);

    check_http("GET /index?q=1 HTTP/1.1\r\nAccept: */*\r\nhOsT: Courses.Example.:8080\t\r\n\r\n", 8080,
               WEB_IDENTITY_FOUND, "courses.example");
    check_http("HEAD / HTTP/1.0\r\nHost: 192.0.2.1\r\n\r\n", 80, WEB_IDENTITY_FOUND, "192.0.2.1");
    check_http("HEAD / HTTP/1.1\r\n\r\n", 80, WEB_IDENTITY_UNKNOWN, NULL);
    check_http("HEAD / HTTP/1.1\r\nHost: courses.example:81\r\n\r\n", 80, WEB_IDENTITY_INVALID, NULL);
    check_http("GET / HTTP/1.1\r\nHost: one.test\r\nHost: two.test\r\n\r\n", 80, WEB_IDENTITY_INVALID, NULL);
    check_http("GET / HTTP/1.1\r\nHost: label-.example\r\n\r\n", 80, WEB_IDENTITY_INVALID, NULL);
    check_http("POST / HTTP/1.1\r\nHost: courses.example\r\n\r\n", 80, WEB_IDENTITY_UNKNOWN, NULL);
    check_http("CONNECT courses.example:443 HTTP/1.1\r\n\r\n", 80, WEB_IDENTITY_UNKNOWN, NULL);
    check_http("GET http://courses.example/ HTTP/1.1\r\nHost: courses.example\r\n\r\n", 80,
               WEB_IDENTITY_UNKNOWN, NULL);
    check_http("GET / HTTP/1.1\r\nHost: courses.example\r\nContent-Length: 0\r\n\r\n", 80,
               WEB_IDENTITY_UNKNOWN, NULL);
    check_http("GET / HTTP/1.1\r\nHost: courses.example\r\nTransfer-Encoding: chunked\r\n\r\n", 80,
               WEB_IDENTITY_UNKNOWN, NULL);
    check_http("GET / HTTP/1.1\r\nHost: courses.example\r\nConnection: keep-alive, Upgrade\r\n\r\n", 80,
               WEB_IDENTITY_UNKNOWN, NULL);
    check_http("GET / HTTP/1.1\r\nHost: courses.example\r\n\r\nGET /next", 80, WEB_IDENTITY_UNKNOWN, NULL);
    char host[WEB_IDENTITY_HOST_SIZE];
    uint8_t limit[WEB_IDENTITY_MAX_BYTES] = {0};
    assert(WebIdentityParseTls(limit, sizeof(limit) + 1, host) == WEB_IDENTITY_INVALID && !*host);
    memset(limit, 'x', sizeof(limit));
    assert(WebIdentityParseHttp(limit, sizeof(limit), 80, host) == WEB_IDENTITY_INVALID && !*host);
    puts("Firewall web identity parser passed");
    return 0;
}
