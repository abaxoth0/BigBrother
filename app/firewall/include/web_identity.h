/**
 * @file web_identity.h
 * @brief Identify clear website authorities in bounded, ordered TCP data.
 */
#ifndef WEB_IDENTITY_H
#define WEB_IDENTITY_H

#include <stddef.h>
#include <stdint.h>

#define WEB_IDENTITY_MAX_BYTES 16384
#define WEB_IDENTITY_HOST_SIZE 254

/** @brief MORE requests additional contiguous stream bytes. OUTER_NAME supplies the public SNI of an ECH offer. */
typedef enum WebIdentityResult {
    WEB_IDENTITY_MORE,
    WEB_IDENTITY_FOUND,
    WEB_IDENTITY_OUTER_NAME,
    WEB_IDENTITY_UNKNOWN,
    WEB_IDENTITY_INVALID
} WebIdentityResult;

/**
 * @brief Read the first ClientHello, including a handshake fragmented across TLS records.
 * @param data Ordered bytes starting at the first TLS record.
 * @param length Number of available bytes.
 * @param host Output buffer of WEB_IDENTITY_HOST_SIZE bytes.
 * @return FOUND for a clear DNS SNI. An ECH offer produces OUTER_NAME. Missing SNI produces UNKNOWN.
 */
WebIdentityResult WebIdentityParseTls(const uint8_t* data, size_t length, char host[WEB_IDENTITY_HOST_SIZE]);

/**
 * @brief Identify one bodyless origin-form HTTP/1 GET or HEAD request.
 * @param data Ordered bytes from the start of the request through the end of the headers.
 * @param length Number of available bytes.
 * @param destination_port TCP destination port, checked against any explicit Host port.
 * @param host Output buffer of WEB_IDENTITY_HOST_SIZE bytes.
 * @return FOUND for a single valid Host. Unsupported methods, framing or trailing bytes produce UNKNOWN.
 */
WebIdentityResult WebIdentityParseHttp(const uint8_t* data, size_t length, uint16_t destination_port,
                                       char host[WEB_IDENTITY_HOST_SIZE]);

#endif
