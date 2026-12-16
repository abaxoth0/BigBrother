/** @file application_tcp.h
 * @brief Optional administrator grants scoped to a Windows executable and one TCP endpoint.
 */
#ifndef BB_APPLICATION_TCP_H
#define BB_APPLICATION_TCP_H

#include <stdbool.h>
#include <stdint.h>

typedef struct ApplicationTcp ApplicationTcp;

/** @brief Read local rules and verify executable digests once on the packet worker. */
ApplicationTcp* ApplicationTcpLoad(const char* config_path);
/** @brief Release pinned executable and process handles. Accepts a null policy. */
void ApplicationTcpClose(ApplicationTcp* policy);
/** @brief Forget a cached application when a new outbound connection opens, even while filtering is paused. */
void ApplicationTcpForget(ApplicationTcp* policy, uint16_t sport);
/** @brief Match an outbound IPv4 TCP socket to a live, approved process. Addresses and ports are host-order. */
bool ApplicationTcpAllowed(ApplicationTcp* policy, uint32_t src, uint32_t dst, uint16_t sport,
                           uint16_t dport);
/** @brief Match an outbound IPv6 TCP socket using 16-byte network-order addresses and host-order ports. */
bool ApplicationTcpAllowed6(ApplicationTcp* policy, const void* src, const void* dst, uint16_t sport,
                            uint16_t dport);

#endif
