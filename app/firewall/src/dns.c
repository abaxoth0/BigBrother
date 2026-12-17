/** @file dns.c
 * @brief DNS packet parser implementation.
 */

#include "../include/dns.h"
#include "../include/common.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <string.h>
#include <stdio.h>
#include <stdlib.h>

// DNS spec
// https://datatracker.ietf.org/doc/html/rfc1035

#define DNS_TYPE_A     1   // IPv4 address (A record)
#define DNS_TYPE_NS    2   // Name server
#define DNS_TYPE_CNAME 5   // Canonical name (alias)
#define DNS_TYPE_SOA   6   // Start of authority
#define DNS_TYPE_PTR   12  // Pointer (reverse DNS)
#define DNS_TYPE_MX    15  // Mail exchange
#define DNS_TYPE_TXT   16  // Text record
#define DNS_TYPE_AAAA  28  // IPv6 address (quad-A)
#define DNS_TYPE_SRV   33  // Service location
#define DNS_TYPE_ANY   255 // Any type (wildcard)

#define DNS_CLASS_IN   1   // Internet class

/** @brief Decode one complete hostname, rejecting ambiguous encodings and pointer cycles. */
static size_t read_name(const uint8_t *data, size_t size, size_t offset, char out[DNS_MAX_STR_DOMAIN_LEN]) {
    size_t written = 0, end = 0;
    for (unsigned hops = 0; offset < size && hops < 256; ++hops) {
        size_t label = data[offset++];
        if (!label) {
            out[written] = 0;
            return end ? end : offset;
        }
        if (label >= 0xc0) {
            if (offset >= size) return 0;
            size_t target = ((label & 0x3f) << 8) | data[offset++];
            if (target >= offset - 2) return 0;
            if (!end) end = offset;
            offset = target;
            continue;
        }
        if (label > 63 || label > size - offset || written + label + (written != 0) > 253) return 0;
        if (written) out[written++] = '.';
        for (size_t i = 0; i < label; ++i) {
            unsigned char ch = data[offset++];
            if (ch <= ' ' || ch >= 127 || ch == '.' || ch == 92) return 0;
            out[written++] = ch >= 'A' && ch <= 'Z' ? ch + ('a' - 'A') : ch;
        }
    }
    return 0;
}

/** @brief Read an unaligned network-order word. */
static uint16_t word(const uint8_t *p) {
    return (uint16_t)((p[0] << 8) | p[1]);
}
bool DnsIsDnsPacket(const uint8_t* payload, size_t payload_len) {
    if (payload == NULL || payload_len < sizeof(DnsHeader)) {
        return false;
    }

    DnsHeader* hdr = (DnsHeader*)payload;
    uint16_t flags = ntohs(hdr->flags);

    // Opcode: bits 11-14 of flags field.
    // 0xF is 0b00001111
    uint8_t opcode = (flags >> 11) & 0xF;

    if (opcode != DNS_QUERY_OPCODE) {
        return false;
    }

    uint16_t qdcount = ntohs(hdr->question_count);
    if (qdcount == 0) {
        return false;
    }

    return payload_len >= DNS_MIN_REQ_LEN;
}

size_t DnsGetQuestionEnd(const uint8_t* payload, size_t payload_len) {
    if (payload == NULL || payload_len < sizeof(DnsHeader)) {
        return 0;
    }

    DnsHeader* hdr = (DnsHeader*)payload;
    uint16_t qdcount = ntohs(hdr->question_count);
    if (qdcount == 0) return 0;

    size_t offset = sizeof(DnsHeader);
    while (offset < payload_len) {
        uint8_t label_len = payload[offset++];
        if (label_len == 0) {
            if (offset - sizeof(DnsHeader) > DNS_MAX_DOMAIN_LEN ||
                payload_len - offset < 4) return 0;
            return offset + 4;
        }
        // A compressed question could point into records removed from the reply.
        if (label_len > 63 || payload_len - offset < label_len) return 0;
        offset += label_len;
        if (offset - sizeof(DnsHeader) >= DNS_MAX_DOMAIN_LEN) return 0;
    }
    return 0;
}

DnsPacket DnsParse(const uint8_t* payload, size_t payload_len) {
    DnsPacket packet = {0};

    if (!DnsIsDnsPacket(payload, payload_len)) {
        return packet;
    }

    packet.header.transaction_id = word(payload);
    packet.header.flags = word(payload + 2);
    packet.header.question_count = word(payload + 4);
    packet.header.answer_count = word(payload + 6);
    packet.header.authority_count = word(payload + 8);
    packet.header.additional_count = word(payload + 10);
    if (packet.header.question_count != 1) return packet;
    packet.is_response = (packet.header.flags & 0x8000) != 0;

    size_t offset = read_name(payload, payload_len, sizeof(DnsHeader), packet.question.domain);
    if (!offset || offset + 4 > payload_len || !packet.question.domain[0]) return packet;
    packet.question.type = word(payload + offset);
    packet.question.qclass = word(payload + offset + 2);
    offset += 4;
    packet.is_valid = true;
    if (!packet.is_response || (packet.header.flags & 0x020f) ||
        (packet.question.type != DNS_TYPE_A && packet.question.type != DNS_TYPE_AAAA) ||
        packet.question.qclass != DNS_CLASS_IN) return packet;

    struct Alias { char owner[256], target[256]; uint32_t ttl; } aliases[DNS_MAX_IPS];
    size_t num_alias = 0;
    for (unsigned i = 0; i < packet.header.answer_count; ++i) {
        char owner[256];
        offset = read_name(payload, payload_len, offset, owner);
        if (!offset || offset + 10 > payload_len) goto invalid;
        unsigned type = word(payload + offset), cls = word(payload + offset + 2);
        uint32_t ttl = ((uint32_t)word(payload + offset + 4) << 16) | word(payload + offset + 6);
        unsigned len = word(payload + offset + 8);
        offset += 10;
        if (len > payload_len - offset) goto invalid;
        if (cls == DNS_CLASS_IN && type == DNS_TYPE_CNAME) {
            if (num_alias == DNS_MAX_IPS) goto invalid;
            struct Alias *alias = &aliases[num_alias++];
            strcpy(alias->owner, owner);
            if (read_name(payload, payload_len, offset, alias->target) != offset + len) goto invalid;
            alias->ttl = ttl;
        } else if (cls == DNS_CLASS_IN && type == packet.question.type && packet.answer_count < DNS_MAX_IPS) {
            if (len != (type == DNS_TYPE_A ? IP_V4_SIZE : IP_V6_SIZE)) goto invalid;
            DnsAnswer *record = &packet.answers[packet.answer_count++];
            strcpy(record->domain, owner);
            record->ip.v6 = type == DNS_TYPE_AAAA;
            memcpy(record->ip.bytes, payload + offset, len);
            record->ttl = ttl;
        }
        offset += len;
    }
    const char *terminal = packet.question.domain;
    uint32_t chain_ttl = UINT32_MAX;
    for (size_t depth = 0;; ++depth) {
        const struct Alias *next = NULL;
        for (size_t i = 0; i < num_alias; ++i) {
            if (strcmp(terminal, aliases[i].owner)) continue;
            if (next) goto invalid;
            next = &aliases[i];
        }
        if (!next) break;
        if (depth == num_alias) goto invalid;
        terminal = next->target;
        if (chain_ttl > next->ttl) chain_ttl = next->ttl;
    }
    unsigned kept = 0;
    for (unsigned i = 0; i < packet.answer_count; ++i) {
        if (strcmp(terminal, packet.answers[i].domain)) continue;
        if (packet.answers[i].ttl > chain_ttl) packet.answers[i].ttl = chain_ttl;
        packet.answers[kept++] = packet.answers[i];
    }
    packet.answer_count = kept;
    return packet;
invalid:
    packet.answer_count = 0;
    packet.is_valid = false;
    return packet;
}

// Same matching as DnsCheckDomainLower's caller contract: both inputs are
// expected to be already lowercased (the pattern is pre-lowercased at whitelist
// load time, the domain is lowercased once by the caller). Avoids per-entry
// re-lowercasing on the packet/DNS hot paths. Does not modify either input.
int DnsCheckDomainLower(const char* domain_lower, const char* pattern_lower) {
    if (domain_lower == NULL) {
        return -1;
    }

    size_t pattern_len = strlen(pattern_lower);
    int is_substring = 0;
    char substring[DNS_MAX_STR_DOMAIN_LEN];
    const char* pattern = pattern_lower;

    if (pattern_lower[0] == '"' && pattern_len >= 2 &&
        pattern_lower[pattern_len - 1] == '"') {
        // A lone quote ("") would match every domain — treat as no match.
        if (pattern_len == 2) {
            return 0;
        }
        // Copy without the quotes so the pattern is properly null-terminated
        // (the shared whitelist buffer must not be modified).
        memcpy(substring, pattern_lower + 1, pattern_len - 2);
        substring[pattern_len - 2] = '\0';
        pattern = substring;
        is_substring = 1;
    }

    // Handle pattern matching syntax
    if (is_substring && strstr(domain_lower, pattern) != NULL) {
        return 1;
    }

    // Handle wildcard syntax
    if (pattern[0] == '*' && pattern[1] == '.') {
        const char* suffix = pattern + 2;
        size_t suffix_len = strlen(suffix);
        size_t domain_len = strlen(domain_lower);

        if (domain_len >= suffix_len) {
            const char* pos = domain_lower + domain_len - suffix_len;
            if (strcmp(pos, suffix) == 0 && (domain_len == suffix_len || *(pos - 1) == '.')) {
                return 1;
            }
        }
    }

    // Handle exact match
    if (strcmp(domain_lower, pattern) == 0) {
        return 1;
    }

    return 0;
}
