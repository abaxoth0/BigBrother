/** @file ip_address.h
 * @brief Family-tagged network bytes shared by rule, DNS and flow keys.
 */
#ifndef BB_IP_ADDRESS_H
#define BB_IP_ADDRESS_H

#include <stdint.h>
#include <stdbool.h>
#include <string.h>

/** @brief All bytes are initialized so the entire value can serve as an exact hash key. */
typedef struct {
    uint8_t bytes[16];
    uint8_t v6;
} IpAddress;

/** @brief Convert a host-order IPv4 integer into a cache key. */
static inline IpAddress Ip4(uint32_t ip) {
    return (IpAddress){{ip >> 24, ip >> 16, ip >> 8, ip}, 0};
}

/** @brief Recover the host-order integer for an IPv4-only Windows API. */
static inline uint32_t Ip4Host(IpAddress ip) {
    return (uint32_t)ip.bytes[0] << 24 | (uint32_t)ip.bytes[1] << 16 |
           (uint32_t)ip.bytes[2] << 8 | ip.bytes[3];
}

/** @brief Copy 16 network-order bytes, including from unaligned packets. */
static inline IpAddress Ip6(const void* bytes) {
    IpAddress ip = {.v6 = 1};
    memcpy(ip.bytes, bytes, sizeof(ip.bytes));
    return ip;
}

/** @brief Compare addresses without aliasing IPv4 and IPv6. */
static inline bool IpEqual(IpAddress a, IpAddress b) {
    return memcmp(&a, &b, sizeof(a)) == 0;
}

/** @brief Mix both prefix and interface identifier for bounded flow tables. */
static inline uint32_t IpHash(IpAddress ip) {
    uint32_t key = ip.v6;
    for (unsigned i = 0; i < (ip.v6 ? 16 : 4); ++i) {
        key = (key ^ ip.bytes[i]) * 16777619u;
    }
    return key;
}
#endif
