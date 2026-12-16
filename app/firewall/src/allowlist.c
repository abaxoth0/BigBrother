/**
 * @file allowlist.c
 * @brief Rule parsing, priority matching and expiring DNS address caches.
 */

#include "../include/allowlist.h"
#include "../include/common.h"
#include "../include/dns.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <stdio.h>

/**
 * @brief Reserve space for at least count + n elements without losing the old allocation.
 * @return 0 on success, -1 if growth overflows or allocation fails.
 */
static int grow(void** elems, size_t* cap, size_t elem_size, size_t count, size_t n, size_t initial_cap) {
    if (count + n <= *cap) {
        return 0;
    }

    size_t new_cap = *cap > 0 ? *cap : initial_cap;
    while (count + n > new_cap) {
        if (new_cap > SIZE_MAX / 2) {
            return -1;
        }
        new_cap *= 2;
    }

    void* tmp = realloc(*elems, new_cap * elem_size);
    if (!tmp) {
        return -1;
    }

    *elems = tmp;
    *cap = new_cap;
    return 0;
}

void WhitelistInit(Whitelist* wl) {
    if (!wl) {
        return;
    }

    WhitelistFree(wl);
    wl->capacity = WHITELIST_INITIAL_CAPACITY;
    wl->entries = calloc(wl->capacity, sizeof(WhitelistEntry));
    if (!wl->entries) {
        wl->capacity = 0;
    }
}

/** @brief Consume one decimal port (0–65535); advance the cursor only on success. */
static int parse_port(const char** cursor, unsigned* value) {
    const char* p = *cursor;
    if (*p < '0' || *p > '9') {
        return -1;
    }

    unsigned n = 0;
    do {
        n = n * 10 + (*p++ - '0');
        if (n > 65535) {
            return -1;
        }
    } while (*p >= '0' && *p <= '9');

    *cursor = p;
    *value = n;
    return 0;
}

/** @brief Read an optional [N] prefix; absent priorities default to zero, malformed ones return -1. */
static int read_priority(const char** cursor, int32_t* priority, int* explicit_priority) {
    const char* p = *cursor;
    *explicit_priority = *p == '[' && p[1 + strspn(p + 1, "0123456789")] == ']';
    *priority = 0;
    if (!*explicit_priority) {
        return 0;
    }

    p++;
    if (*p < '0' || *p > '9') {
        return -1;
    }

    int32_t value = 0;
    while (*p >= '0' && *p <= '9') {
        int digit = *p++ - '0';
        if (value > (INT32_MAX - digit) / 10) {
            return -1;
        }
        value = value * 10 + digit;
    }

    if (*p++ != ']') {
        return -1;
    }
    while (*p == ' ' || *p == '\t') {
        p++;
    }

    *cursor = p;
    *priority = value;
    return 0;
}

/**
 * @brief Parse a port, range or pipe-separated list, with optional outer braces.
 * @param entry Zero-initialized rule that owns any allocated ranges, including on failure.
 * @param text Port expression following the host's colon.
 * @return 0 on success, -1 on invalid syntax or allocation failure.
 */
static int parse_rule_ports(WhitelistEntry* entry, const char* text) {
    const char* cursor = text;
    int braces = *cursor == '{';
    if (braces) {
        cursor++;
    }

    size_t capacity = 0;
    for (;;) {
        unsigned first, last;
        if (parse_port(&cursor, &first) != 0) {
            return -1;
        }

        last = first;
        if (*cursor == '-') {
            cursor++;
            if (parse_port(&cursor, &last) != 0 || first > last) {
                return -1;
            }
        }

        if (grow((void**)&entry->ports, &capacity, sizeof(PortRange), entry->port_count, 1, 4)) {
            return -1;
        }
        entry->ports[entry->port_count++] = (PortRange){first, last};

        if (*cursor != '|') {
            break;
        }
        cursor++;
    }

    if (braces && *cursor++ != '}') {
        return -1;
    }
    return *cursor ? -1 : 0;
}

/**
 * @brief Append a parsed rule unless its priority-prefixed text already exists.
 * @param wl Destination list; sorting is left to the caller.
 * @param body Rule text after its optional priority prefix, retaining any leading '!'.
 * @param priority Effective priority after applying the list default.
 * @return 0 on success (including duplicates), -1 without changing the list on failure.
 */
static int add_rule(Whitelist* wl, const char* body, int32_t priority) {
    if (!wl || !body || !*body) {
        return -1;
    }

    WhitelistEntry entry = {0};
    entry.priority = priority;
    int exception = *body == '!';
    const char* text = exception ? body + 1 : body;
    bool bracketed = *text == '[';
    const char* end;
    const char* colon;
    if (bracketed) {
        end = strchr(++text, ']');
        if (!end || (end[1] && end[1] != ':')) return -1;
        colon = end[1] ? end + 1 : NULL;
    } else {
        if (strchr(text, '[') || strchr(text, ']')) return -1;
        colon = strchr(text, ':');
        end = colon ? colon : text + strlen(text);
    }
    size_t host_len = end - text;
    if (!host_len || host_len >= MAX_DOMAIN_LEN) return -1;

    memcpy(entry.domain, text, host_len);
    STR_COPY_LOWER(entry.pattern_lower, entry.domain, MAX_DOMAIN_LEN);
    ToLowerInplace(entry.pattern_lower);

    if (bracketed) {
        struct in6_addr addr;
        if (strchr(entry.domain, '%') || inet_pton(AF_INET6, entry.domain, &addr) != 1 ||
            IN6_IS_ADDR_V4MAPPED(&addr)) return -1;
        entry.is_ip = 1;
        entry.ip = Ip6(&addr);
    } else {
        struct in_addr addr;
        entry.is_ip = inet_pton(AF_INET, entry.domain, &addr) == 1;
        if (entry.is_ip) entry.ip = Ip4(ntohl(addr.s_addr));
    }

    if (colon && parse_rule_ports(&entry, colon + 1) != 0) {
        goto invalid;
    }

    size_t text_size = strlen(body) + 32;
    entry.text = malloc(text_size);
    if (!entry.text) {
        goto invalid;
    }
    if (priority) {
        snprintf(entry.text, text_size, "[%d]%s", (int)priority, body);
    } else {
        snprintf(entry.text, text_size, "%s", body);
    }

    for (size_t i = 0; i < wl->count; i++) {
        if (_stricmp(wl->entries[i].text, entry.text) == 0) {
            free(entry.text);
            free(entry.ports);
            return 0;
        }
    }

    if (grow((void**)&wl->entries, &wl->capacity, sizeof(WhitelistEntry), wl->count, 1,
             WHITELIST_INITIAL_CAPACITY)) {
        goto invalid;
    }

    entry.added_time = time(NULL);
    wl->entries[wl->count++] = entry;
    return 0;

invalid:
    free(entry.text);
    free(entry.ports);
    return -1;
}

/** @brief Sort highest priority first, then use rule text for deterministic ordering. */
static int compare_priority(const void* left, const void* right) {
    const WhitelistEntry* a = left;
    const WhitelistEntry* b = right;
    if (a->priority != b->priority) {
        return (b->priority > a->priority) - (b->priority < a->priority);
    }
    return strcmp(a->text, b->text);
}

/** @brief Restore the ordering required by the merged allow/exclusion lookup. */
static void sort_rules(Whitelist* wl) {
    if (wl->count > 1) {
        qsort(wl->entries, wl->count, sizeof(*wl->entries), compare_priority);
    }
}

int WhitelistAdd(Whitelist* wl, const char* text) {
    if (!wl || !text) {
        return -1;
    }

    int32_t priority;
    int explicit_priority;
    if (read_priority(&text, &priority, &explicit_priority) != 0) {
        return -1;
    }

    int result = add_rule(wl, text, priority);
    if (result == 0) {
        sort_rules(wl);
    }
    return result;
}

void WhitelistClear(Whitelist* wl) {
    if (!wl) {
        return;
    }

    for (size_t i = 0; i < wl->count; i++) {
        free(wl->entries[i].text);
        free(wl->entries[i].ports);
    }
    wl->count = 0;
}

void WhitelistFree(Whitelist* wl) {
    if (!wl) {
        return;
    }

    WhitelistClear(wl);
    free(wl->entries);
    wl->entries = NULL;
    wl->capacity = 0;
}

/** @brief Match a destination port; negative values match only unrestricted rules. */
static int port_matches(const WhitelistEntry* rule, int port) {
    if (!rule->port_count) {
        return 1;
    }
    if (port < 0) {
        return 0;
    }

    for (size_t i = 0; i < rule->port_count; i++) {
        if (port >= rule->ports[i].first && port <= rule->ports[i].last) {
            return 1;
        }
    }
    return 0;
}

int WhitelistMatches(const Whitelist* wl, const char* domain, int port) {
    for (size_t i = 0; i < wl->count; i++) {
        if ((port == RULE_ANY_PORT || port_matches(&wl->entries[i], port)) &&
            DnsCheckDomainLower(domain, wl->entries[i].pattern_lower)) {
            return 1;
        }
    }
    return 0;
}

/** @brief Match a rule against unexpired names associated with one address. */
static int rule_matches_domains(const WhitelistEntry* rule, const AllowedIp* entry, time_t now) {
    if (entry) {
        for (const CachedDomain* d = entry->domains; d; d = d->next) {
            if (d->expires > now && DnsCheckDomainLower(d->domain, rule->pattern_lower)) {
                return 1;
            }
        }
    }
    return 0;
}

/** @brief Match the port and either a literal IP address or a name from either DNS cache. */
static int rule_matches_ip(const WhitelistEntry* rule, const AllowedIp* learned, const AllowedIp* blocked,
                           IpAddress ip, int port, time_t now) {
    if (!port_matches(rule, port)) {
        return 0;
    }
    if (rule->is_ip) {
        return IpEqual(rule->ip, ip);
    }
    return rule_matches_domains(rule, learned, now) || rule_matches_domains(rule, blocked, now);
}

int WhitelistAllows(const Whitelist* wl, const Whitelist* bl, const IpAllowlist* al,
                    const IpAllowlist* blocked, IpAddress ip, int port, time_t now) {
    if (!wl->count) {
        return 0;
    }

    AllowedIp* learned_entry = NULL;
    AllowedIp* blocked_entry = NULL;
    HASH_FIND(hh, al->head, &ip, sizeof(ip), learned_entry);
    HASH_FIND(hh, blocked->head, &ip, sizeof(ip), blocked_entry);

    size_t allow = 0, deny = 0;
    // Merge priority-descending arrays, checking exclusions first on ties.
    while (allow < wl->count || deny < bl->count) {
        int excluded = deny < bl->count &&
                       (allow == wl->count || bl->entries[deny].priority >= wl->entries[allow].priority);
        const WhitelistEntry* rule = excluded ? &bl->entries[deny++] : &wl->entries[allow++];
        if (rule_matches_ip(rule, learned_entry, blocked_entry, ip, port, now)) {
            return !excluded;
        }
    }
    return 0;
}

/** @brief Return the highest matching request priority, or -1 when no rule applies. */
static int64_t request_priority(const Whitelist *list, const char *host, IpAddress ip, int port, int direct_allow) {
    for (size_t i = 0; i < list->count; ++i) {
        const WhitelistEntry *rule = &list->entries[i];
        if (!port_matches(rule, port) || (direct_allow && !rule->port_count)) continue;
        if (rule->is_ip ? IpEqual(rule->ip, ip) : host && DnsCheckDomainLower(host, rule->pattern_lower))
            return rule->priority;
    }
    return -1;
}

int WhitelistAllowsRequest(const Whitelist *wl, const Whitelist *bl, const char *host, IpAddress ip, int port) {
    return request_priority(wl, host, ip, port, host == NULL) > request_priority(bl, host, ip, port, 0);
}

int WhitelistAllowsResolution(const Whitelist* wl, const Whitelist* bl, const char* host) {
    if (!host || !*host) {
        return 0;
    }
    uint64_t blocked[1024] = {0};
    size_t allow = 0, deny = 0;
    while (allow < wl->count) {
        int excluded = deny < bl->count && bl->entries[deny].priority >= wl->entries[allow].priority;
        const WhitelistEntry* rule = excluded ? &bl->entries[deny++] : &wl->entries[allow++];
        if (rule->is_ip || !DnsCheckDomainLower(host, rule->pattern_lower)) {
            continue;
        }
        if (!rule->port_count && excluded) {
            return 0;
        }
        // A DNS question has no port. Apply higher-priority exclusions to whole ranges at a time.
        for (size_t i = 0; i < (rule->port_count ? rule->port_count : 1); ++i) {
            unsigned first = rule->port_count ? rule->ports[i].first : 0;
            unsigned last = rule->port_count ? rule->ports[i].last : UINT16_MAX;
            for (unsigned word = first / 64; word <= last / 64; ++word) {
                uint64_t mask = UINT64_MAX;
                if (word == first / 64) {
                    mask <<= first % 64;
                }
                if (word == last / 64) {
                    mask &= UINT64_MAX >> (63 - last % 64);
                }
                if (excluded) {
                    blocked[word] |= mask;
                } else if (mask & ~blocked[word]) {
                    return 1;
                }
            }
        }
    }
    return 0;
}

int WhitelistAllowsOuterName(const Whitelist *wl, const Whitelist *bl, const char *host, IpAddress ip, int port) {
    if (!host || !*host) {
        return 0;
    }
    for (size_t i = 0; i < wl->count; ++i) {
        const WhitelistEntry *rule = &wl->entries[i];
        if (!rule->is_ip && rule->pattern_lower[0] != '"' && port_matches(rule, port) &&
            DnsCheckDomainLower(host, rule->pattern_lower)) {
            return rule->priority > request_priority(bl, host, ip, port, 0);
        }
    }
    return 0;
}

int WhitelistLoadFromData(Whitelist* wl, Whitelist* bl, const char* data, size_t size) {
    if (!wl || !bl || !data || size == 0) {
        return -1;
    }

    Whitelist next_wl = {0}, next_bl = {0};

    char* copy = malloc(size + 1);
    if (!copy) {
        return -1;
    }
    memcpy(copy, data, size);
    copy[size] = '\0';

    // Split on newlines without strtok (strtok uses static state and races when
    // multiple IPC handlers run concurrently).
    char* line = copy;
    int32_t default_priority = 0;
    int seen_content = 0;
    while (line) {
        char* next = strchr(line, '\n');
        if (next) {
            *next = '\0';
        }

        while (*line == ' ' || *line == '\t' || *line == '\r') {
            line++;
        }
        size_t len = strlen(line);
        while (len > 0 && (line[len - 1] == '\n' || line[len - 1] == '\r' || line[len - 1] == ' ' ||
                           line[len - 1] == '\t')) {
            line[--len] = '\0';
        }

        if (len > 0 && line[0] != '#' && line[0] != ';') {
            const char* body = line;
            int32_t priority;
            int explicit_priority;
            if (read_priority(&body, &priority, &explicit_priority) != 0) {
                goto invalid;
            }

            if (explicit_priority && !*body) {
                if (seen_content) {
                    goto invalid;
                }
                default_priority = priority;
            } else {
                if (!explicit_priority) {
                    priority = default_priority;
                }
                if (add_rule(*body == '!' ? &next_bl : &next_wl, body, priority) != 0) {
                    goto invalid;
                }
            }

            seen_content = 1;
        }

        line = next ? next + 1 : NULL;
    }

    free(copy);
    sort_rules(&next_wl);
    sort_rules(&next_bl);
    WhitelistFree(wl);
    WhitelistFree(bl);
    *wl = next_wl;
    *bl = next_bl;
    return 0;
invalid:
    WhitelistFree(&next_wl);
    WhitelistFree(&next_bl);
    free(copy);
    return -1;
}

/** @brief Release an entire owned chain of cached domain names. */
static void free_domains(CachedDomain* domain) {
    while (domain) {
        CachedDomain* next = domain->next;
        free(domain);
        domain = next;
    }
}

void IpAllowlistClear(IpAllowlist* al) {
    if (!al) {
        return;
    }
    AllowedIp* entry;
    AllowedIp* tmp;
    HASH_ITER(hh, al->head, entry, tmp) {
        HASH_DEL(al->head, entry);
        free_domains(entry->domains);
        free(entry);
    }
    al->head = NULL;
    al->count = 0;
}

void IpAllowlistFree(IpAllowlist* al) {
    IpAllowlistClear(al);
}

void IpAllowlistInit(IpAllowlist* al) {
    if (!al) {
        return;
    }
    al->head = NULL;
    al->count = 0;
    al->last_sweep = 0;
}

void IpAllowlistCleanup(IpAllowlist* al) {
    if (!al) {
        return;
    }

    time_t now = time(NULL);
    AllowedIp* entry;
    AllowedIp* tmp;
    HASH_ITER(hh, al->head, entry, tmp) {
        CachedDomain** d = &entry->domains;
        while (*d) {
            if ((*d)->expires <= now) {
                CachedDomain* old = *d;
                *d = old->next;
                free(old);
            } else {
                d = &(*d)->next;
            }
        }

        if (!entry->domains) {
            HASH_DEL(al->head, entry);
            free(entry);
            al->count--;
        }
    }

    al->last_sweep = now;
}

int IpAllowlistAdd(IpAllowlist* al, IpAddress ip, const char* domain, uint32_t ttl) {
    if (!al || !domain || strlen(domain) >= MAX_DOMAIN_LEN) {
        return -1;
    }

    if (!ttl) ttl = 1;
    time_t now = time(NULL);
    if (now - al->last_sweep >= IP_ALLOWLIST_SWEEP_INTERVAL) {
        IpAllowlistCleanup(al);
    }

    AllowedIp* entry = NULL;
    HASH_FIND(hh, al->head, &ip, sizeof(ip), entry);
    CachedDomain* d = entry ? entry->domains : NULL;
    for (; d; d = d->next) {
        if (_stricmp(d->domain, domain) == 0) {
            d->expires = now + ttl;
            return 0;
        }
    }

    d = calloc(1, sizeof(*d));
    if (!d) {
        return -1;
    }
    STR_COPY_LOWER(d->domain, domain, MAX_DOMAIN_LEN);
    ToLowerInplace(d->domain);
    d->expires = now + ttl;

    if (!entry) {
        entry = calloc(1, sizeof(*entry));
        if (!entry) {
            free(d);
            return -1;
        }
        entry->ip = ip;
        HASH_ADD(hh, al->head, ip, sizeof(ip), entry);
        al->count++;
    }

    d->next = entry->domains;
    entry->domains = d;
    return 0;
}

int IpAllowlistContains(IpAllowlist* al, IpAddress ip) {
    return IpAllowlistLookup(al, ip, time(NULL)) != NULL;
}

const char* IpAllowlistGetDomain(IpAllowlist* al, IpAddress ip) {
    AllowedIp* entry = IpAllowlistLookup(al, ip, time(NULL));
    if (entry) {
        for (CachedDomain* d = entry->domains; d; d = d->next) {
            if (d->expires > time(NULL)) {
                return d->domain;
            }
        }
    }
    return NULL;
}

AllowedIp* IpAllowlistLookup(IpAllowlist* al, IpAddress ip, time_t now) {
    if (!al) {
        return NULL;
    }
    AllowedIp* entry = NULL;
    HASH_FIND(hh, al->head, &ip, sizeof(ip), entry);
    if (entry) {
        for (CachedDomain* d = entry->domains; d; d = d->next) {
            if (d->expires > now) {
                return entry;
            }
        }
    }
    return NULL;
}

int IpAllowlistRemove(IpAllowlist* al, IpAddress ip) {
    if (!al) {
        return 0;
    }
    AllowedIp* entry = NULL;
    HASH_FIND(hh, al->head, &ip, sizeof(ip), entry);
    if (!entry) {
        return 0;
    }
    HASH_DEL(al->head, entry);
    free_domains(entry->domains);
    free(entry);
    al->count--;
    return 1;
}

void IpAllowlistPurgeUnowned(IpAllowlist* al, const Whitelist* wl, const Whitelist* other) {
    if (!al || !wl) {
        return;
    }

    AllowedIp* entry;
    AllowedIp* tmp;
    HASH_ITER(hh, al->head, entry, tmp) {
        CachedDomain** d = &entry->domains;
        while (*d) {
            if (!WhitelistMatches(wl, (*d)->domain, RULE_ANY_PORT) &&
                (!other || !WhitelistMatches(other, (*d)->domain, RULE_ANY_PORT))) {
                CachedDomain* old = *d;
                *d = old->next;
                free(old);
            } else {
                d = &(*d)->next;
            }
        }

        if (!entry->domains) {
            HASH_DEL(al->head, entry);
            free(entry);
            al->count--;
        }
    }
}
