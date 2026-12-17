/** @file network_policy.h
 * @brief IP bootstrap peers and service-owned socket authorization.
 */
#ifndef BB_NETWORK_POLICY_H
#define BB_NETWORK_POLICY_H

#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <stdint.h>
#include <stdbool.h>

/** @brief SCM service PID pinned by a process handle. */
typedef struct {
    DWORD pid;
    HANDLE process;
} ServiceIdentity;

/** @brief Short-lived owner of one fully identified IPv4 TCP socket. */
typedef struct {
    uint32_t src, dst;
    unsigned short sport, dport;
    DWORD pid;
    ULONGLONG until;
} SocketOwner;

/** @brief Endpoint and adapter snapshot owned by the packet worker. */
typedef struct {
    IP_ADAPTER_ADDRESSES* adapters;
    ULONGLONG refresh_at;
    uint32_t server;
    unsigned server_port;
    bool managed_web;
    ServiceIdentity backend, proxy, server_service;
    SocketOwner trusted[256];
} NetworkPolicy;

/** @brief Refresh administrator-controlled endpoint and adapter settings on the packet thread. */
void NetworkPolicyRefresh(NetworkPolicy* policy, const char* config_path);
/** @brief Release the current adapter snapshot and the pinned service process handles. */
void NetworkPolicyClose(NetworkPolicy* policy);
/** @brief Check whether Windows configured this IPv4 resolver on the traffic interface. */
bool NetworkResolver(const NetworkPolicy* policy, ULONG iface, uint32_t ip);
/** @brief Check the configured IPv6 resolver and its adapter scope. */
bool NetworkResolver6(const NetworkPolicy* policy, ULONG iface, const void* ip);
/** @brief Admit IPv4 management, link discovery and DHCP on their specific endpoints. */
bool NetworkBootstrap(const NetworkPolicy* policy, ULONG iface, bool loopback, uint32_t src, uint32_t dst,
                      bool tcp, unsigned source_port, unsigned dest_port, const void* payload, size_t length);
/** @brief Invalidate previously observed owners before a new outgoing TCP connection. */
void NetworkNewFlow(NetworkPolicy* policy, uint32_t src, uint32_t dst, unsigned sport, unsigned dport);
/** @brief Check the owner of the listening TCP socket before the accepted connection is visible. */
bool NetworkServiceListening(const ServiceIdentity* service, uint32_t ip, unsigned port, bool allow_wildcard);
/** @brief Match both ends of an IPv4 or IPv6 loopback TCP pair to the same PID in one fresh OS snapshot.
 * For an empty handshake packet, port is the initiating endpoint and peer the destination listener.
 */
bool NetworkLocalSocketPair(bool ipv6, unsigned port, unsigned peer, bool handshake);
/** @brief Obtain a unique live TCP owner from a fresh Windows snapshot, or zero. */
DWORD NetworkTcpOwner(uint32_t src, uint32_t dst, unsigned sport, unsigned dport);
/** @brief Obtain a unique unscoped IPv6 owner using 16-byte network-order addresses and host-order ports. */
DWORD NetworkTcpOwner6(const void* src, const void* dst, unsigned sport, unsigned dport);
/** @brief Check a TCP connection against the OS endpoint owner and the expected SCM service. */
bool NetworkServiceFlow(NetworkPolicy* policy, uint32_t src, uint32_t dst, unsigned sport, unsigned dport,
                        const ServiceIdentity* service, bool closing);
#endif
