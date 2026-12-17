/** @file web_identity.c
 *  @brief Parse TLS ClientHello SNI and the authority of a single HTTP/1 request.
 */
#include "../include/web_identity.h"

#include <stdbool.h>
#include <string.h>

/** @brief Read-only byte view bounded by its remaining length. */
typedef struct {
    const uint8_t* bytes;
    size_t size;
} Slice;

/** @brief Decode an available network-order uint16. */
static unsigned read16(const uint8_t* p) {
    return ((unsigned)p[0] << 8) | p[1];
}

/** @brief Consume an exact byte count and optionally return the consumed slice. */
static bool take(Slice* input, size_t count, Slice* out) {
    if (count > input->size) {
        return false;
    }
    if (out) {
        *out = (Slice){input->bytes, count};
    }
    input->bytes += count;
    input->size -= count;
    return true;
}

/** @brief Read a TLS vector prefixed with a one- or two-byte length. */
static bool vector(Slice* input, unsigned width, Slice* out) {
    Slice prefix;
    if (!take(input, width, &prefix)) {
        return false;
    }
    return take(input, width == 1 ? prefix.bytes[0] : read16(prefix.bytes), out);
}

/** @brief Fold only ASCII uppercase letters. */
static uint8_t lower(uint8_t c) {
    return c >= 'A' && c <= 'Z' ? (uint8_t)(c + ('a' - 'A')) : c;
}

/** @brief Recognize an ASCII decimal digit independent of the process locale. */
static bool digit(uint8_t c) {
    return c >= '0' && c <= '9';
}

/** @brief Compare a bounded byte string with an ASCII token. */
static bool equals(Slice text, const char* value, bool ignore_case) {
    if (text.size != strlen(value)) {
        return false;
    }
    for (size_t i = 0; i < text.size; ++i) {
        if ((ignore_case ? lower(text.bytes[i]) : text.bytes[i]) != (uint8_t)value[i]) {
            return false;
        }
    }
    return true;
}

/** @brief Permit canonical dotted IPv4 only in HTTP; SNI host_name carries DNS names. */
static bool canonical_ipv4(Slice name) {
    unsigned octets = 0;
    for (size_t i = 0; i < name.size;) {
        size_t start = i;
        unsigned value = 0;
        while (i < name.size && digit(name.bytes[i])) {
            value = value * 10 + name.bytes[i++] - '0';
            if (value > 255) {
                return false;
            }
        }
        if (start == i || (i - start > 1 && name.bytes[start] == '0') || ++octets > 4) {
            return false;
        }
        if (i < name.size && name.bytes[i++] != '.') {
            return false;
        }
    }
    return octets == 4;
}

/** @brief Normalize DNS labels and optionally accept a canonical HTTP IPv4 authority. */
static bool hostname(Slice name, bool http, char* result) {
    if (http && name.size && name.bytes[name.size - 1] == '.') {
        --name.size;
    }
    if (!name.size || name.size >= WEB_IDENTITY_HOST_SIZE) {
        return false;
    }
    size_t label = 0;
    bool numeric = true;
    for (size_t i = 0; i < name.size; ++i) {
        uint8_t c = lower(name.bytes[i]);
        if (c == '.') {
            if (!label || result[i - 1] == '-') {
                return false;
            }
            label = 0;
            numeric = true;
        } else {
            if (!digit(c) && !(c >= 'a' && c <= 'z') && !(label && c == '-')) {
                return false;
            }
            if (++label > 63) {
                return false;
            }
            numeric = numeric && digit(c);
        }
        result[i] = (char)c;
    }
    if (!label || result[name.size - 1] == '-') {
        return false;
    }
    if (numeric && !(http && canonical_ipv4(name))) {
        return false;
    }
    result[name.size] = 0;
    return true;
}

/** @brief Validate the server_name list and retain its single host_name, if present. */
static bool parse_sni(Slice extension, char* found) {
    Slice names;
    if (!vector(&extension, 2, &names) || extension.size || !names.size) {
        return false;
    }
    while (names.size) {
        Slice kind, name;
        if (!take(&names, 1, &kind) || !vector(&names, 2, &name) || !name.size) {
            return false;
        }
        if (kind.bytes[0] == 0 && (*found || !hostname(name, false, found))) {
            return false;
        }
    }
    return true;
}

/** @brief Read the framed ClientHello body through the end of its extensions. */
static WebIdentityResult client_hello(Slice message, char* host) {
    Slice legacy, session, ciphers, compression, extensions;
    if (!take(&message, 34, &legacy) || legacy.bytes[0] != 3 || legacy.bytes[1] < 1 || legacy.bytes[1] > 3 ||
        !vector(&message, 1, &session) || session.size > 32 || !vector(&message, 2, &ciphers) ||
        !ciphers.size || ciphers.size % 2 || !vector(&message, 1, &compression) || !compression.size) {
        return WEB_IDENTITY_INVALID;
    }
    if (!message.size) {
        return WEB_IDENTITY_UNKNOWN;
    }
    if (!vector(&message, 2, &extensions) || message.size) {
        return WEB_IDENTITY_INVALID;
    }

    char found[WEB_IDENTITY_HOST_SIZE] = {0};
    bool ech = false, sni = false;
    while (extensions.size) {
        Slice kind, value;
        if (!take(&extensions, 2, &kind) || !vector(&extensions, 2, &value)) {
            return WEB_IDENTITY_INVALID;
        }
        switch (read16(kind.bytes)) {
            case 0:
                if (sni || !parse_sni(value, found)) {
                    return WEB_IDENTITY_INVALID;
                }
                sni = true;
                break;
            case 0xfe0d: {
                // Both GREASE and real ECH use the ClientHelloOuter wire format (RFC 9849 section 5).
                Slice header, encapsulated, payload;
                if (ech || !take(&value, 6, &header) || header.bytes[0] != 0 ||
                    !vector(&value, 2, &encapsulated) || !encapsulated.size ||
                    !vector(&value, 2, &payload) || !payload.size || value.size) {
                    return WEB_IDENTITY_INVALID;
                }
                ech = true;
                break;
            }
        }
    }
    if (!*found) {
        return WEB_IDENTITY_UNKNOWN;
    }
    strcpy(host, found);
    return ech ? WEB_IDENTITY_OUTER_NAME : WEB_IDENTITY_FOUND;
}

WebIdentityResult WebIdentityParseTls(const uint8_t* data, size_t length, char host[WEB_IDENTITY_HOST_SIZE]) {
    if (!host) {
        return WEB_IDENTITY_INVALID;
    }
    host[0] = 0;
    if ((!data && length) || length > WEB_IDENTITY_MAX_BYTES) {
        return WEB_IDENTITY_INVALID;
    }

    uint8_t handshake[WEB_IDENTITY_MAX_BYTES];
    size_t assembled = 0;
    for (size_t offset = 0; offset + 5 <= length;) {
        const uint8_t* record = data + offset;
        size_t payload = read16(record + 3);
        offset += 5;
        if (record[0] != 22 || record[1] != 3 || record[2] < 1 || record[2] > 3 || !payload ||
            payload > WEB_IDENTITY_MAX_BYTES - offset) {
            return WEB_IDENTITY_INVALID;
        }
        if (payload > length - offset) {
            return WEB_IDENTITY_MORE;
        }
        memcpy(handshake + assembled, data + offset, payload);
        assembled += payload;
        offset += payload;
        if (handshake[0] != 1) {
            return WEB_IDENTITY_INVALID;
        }
        if (assembled < 4) {
            continue;
        }
        size_t body = ((size_t)handshake[1] << 16) | read16(handshake + 2);
        if (!body || body > WEB_IDENTITY_MAX_BYTES - 9) {
            return WEB_IDENTITY_INVALID;
        }
        if (assembled - 4 >= body) {
            return client_hello((Slice){handshake + 4, body}, host);
        }
    }
    return length < WEB_IDENTITY_MAX_BYTES ? WEB_IDENTITY_MORE : WEB_IDENTITY_INVALID;
}

/** @brief Recognize an HTTP field-name token character. */
static bool field_char(uint8_t c) {
    return digit(c) || (lower(c) >= 'a' && lower(c) <= 'z') || (c && strchr("!#$%&'*+-.^_`|~", c));
}

/** @brief Strip HTTP optional whitespace from a field value. */
static Slice trim_ows(Slice text) {
    while (text.size && (text.bytes[0] == ' ' || text.bytes[0] == '\t')) {
        take(&text, 1, NULL);
    }
    while (text.size && (text.bytes[text.size - 1] == ' ' || text.bytes[text.size - 1] == '\t')) {
        --text.size;
    }
    return text;
}

/** @brief Check connection options for a protocol switch. */
static bool has_upgrade(Slice options) {
    while (options.size) {
        size_t n = 0;
        while (n < options.size && options.bytes[n] != ',') {
            ++n;
        }
        if (equals(trim_ows((Slice){options.bytes, n}), "upgrade", true)) {
            return true;
        }
        take(&options, n < options.size ? n + 1 : n, NULL);
    }
    return false;
}

/** @brief Validate an HTTP authority against the observed destination port. */
static bool parse_host(Slice value, uint16_t destination_port, char* host) {
    const uint8_t* colon = memchr(value.bytes, ':', value.size);
    if (colon) {
        size_t index = (size_t)(colon - value.bytes);
        unsigned port = 0;
        for (size_t i = index + 1; i < value.size; ++i) {
            if (!digit(value.bytes[i])) {
                return false;
            }
            port = port * 10 + value.bytes[i] - '0';
            if (port > 65535) {
                return false;
            }
        }
        if (!port || port != destination_port) {
            return false;
        }
        value.size = index;
    }
    return hostname(value, true, host);
}

/** @brief Check the method, origin-form target and HTTP/1 version. */
static WebIdentityResult request_line(Slice line) {
    const uint8_t* space = memchr(line.bytes, ' ', line.size);
    if (!space) {
        return WEB_IDENTITY_INVALID;
    }
    Slice method = {line.bytes, (size_t)(space - line.bytes)};
    if (!equals(method, "GET", false) && !equals(method, "HEAD", false)) {
        return WEB_IDENTITY_UNKNOWN;
    }
    take(&line, method.size + 1, NULL);
    space = memchr(line.bytes, ' ', line.size);
    if (!space || space == line.bytes) {
        return WEB_IDENTITY_INVALID;
    }
    size_t target_len = (size_t)(space - line.bytes);
    if (line.bytes[0] != '/') {
        return WEB_IDENTITY_UNKNOWN;
    }
    for (size_t i = 0; i < target_len; ++i) {
        if (line.bytes[i] <= 0x20 || line.bytes[i] >= 0x7f || line.bytes[i] == '#') {
            return WEB_IDENTITY_INVALID;
        }
    }
    take(&line, target_len + 1, NULL);
    return equals(line, "HTTP/1.1", false) || equals(line, "HTTP/1.0", false) ? WEB_IDENTITY_FOUND
                                                                              : WEB_IDENTITY_UNKNOWN;
}

WebIdentityResult WebIdentityParseHttp(const uint8_t* data, size_t length, uint16_t destination_port,
                                       char host[WEB_IDENTITY_HOST_SIZE]) {
    if (!host) {
        return WEB_IDENTITY_INVALID;
    }
    host[0] = 0;
    if ((!data && length) || length > WEB_IDENTITY_MAX_BYTES || !destination_port) {
        return WEB_IDENTITY_INVALID;
    }
    char found[WEB_IDENTITY_HOST_SIZE] = {0};
    bool first = true;
    for (size_t start = 0; start < length;) {
        size_t end = start;
        while (end < length && data[end] != '\r') {
            if ((data[end] < 32 && data[end] != '\t') || data[end] == 127) {
                return WEB_IDENTITY_INVALID;
            }
            ++end;
        }
        if (end + 1 >= length) {
            break;
        }
        if (data[end + 1] != '\n') {
            return WEB_IDENTITY_INVALID;
        }
        Slice line = {data + start, end - start};
        start = end + 2;
        if (first) {
            WebIdentityResult request = request_line(line);
            if (request != WEB_IDENTITY_FOUND) {
                return request;
            }
            first = false;
            continue;
        }
        if (!line.size) {
            if (!*found || start != length) {
                return WEB_IDENTITY_UNKNOWN;
            }
            strcpy(host, found);
            return WEB_IDENTITY_FOUND;
        }
        size_t i = 0;
        while (i < line.size && field_char(line.bytes[i])) {
            ++i;
        }
        if (!i || i == line.size || line.bytes[i] != ':') {
            return WEB_IDENTITY_INVALID;
        }
        Slice key = {line.bytes, i};
        Slice value = trim_ows((Slice){line.bytes + i + 1, line.size - i - 1});
        if (equals(key, "host", true)) {
            if (*found || !parse_host(value, destination_port, found)) {
                return WEB_IDENTITY_INVALID;
            }
        } else if (equals(key, "content-length", true) || equals(key, "transfer-encoding", true) ||
                   equals(key, "trailer", true) || equals(key, "upgrade", true) ||
                   (equals(key, "connection", true) && has_upgrade(value))) {
            return WEB_IDENTITY_UNKNOWN;
        }
    }
    return length < WEB_IDENTITY_MAX_BYTES ? WEB_IDENTITY_MORE : WEB_IDENTITY_INVALID;
}
