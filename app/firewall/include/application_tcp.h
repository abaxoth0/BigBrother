/** @file application_tcp.h
 * @brief Optional administrator grants scoped to a Windows executable and one TCP endpoint.
 */
#ifndef BB_APPLICATION_TCP_H
#define BB_APPLICATION_TCP_H

#include <stdbool.h>
#include <stdint.h>
#include "ip_address.h"

typedef struct ApplicationTcp ApplicationTcp;

/** @brief Read local rules and verify executable digests once on the packet worker. */
ApplicationTcp* ApplicationTcpLoad(const char* config_path);
/** @brief Release pinned executable and process handles. Accepts a null policy. */
void ApplicationTcpClose(ApplicationTcp* policy);
/** @brief Forget a cached application when a new outbound connection opens, even while filtering is paused. */
void ApplicationTcpForget(ApplicationTcp* policy, uint16_t sport);
/** @brief Match a TCP socket to a live, approved process. Ports use host byte order. */
bool ApplicationTcpAllowed(ApplicationTcp* policy, IpAddress src, IpAddress dst, uint16_t sport,
                           uint16_t dport);

#endif
