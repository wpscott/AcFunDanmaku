#pragma once

#ifdef __cplusplus
extern "C" {
#endif

/* Opaque client handle. */
typedef struct acfun_client acfun_client;

/* Creates a client from an optional UTF-8 JSON config:
 *   { "roomId": 0, "privateMessages": true, "notifications": true,
 *     "pollSeconds": 120, "queueCapacity": 8192 }
 * Returns NULL on failure. */
acfun_client* acfun_client_create(const char* json_config);

/* Starts the login and monitors in the background. Returns 0 when accepted. */
int acfun_client_start(acfun_client* client);

/* Stops the monitors and wakes a blocked reader. Returns 0 on success. */
int acfun_client_stop(acfun_client* client);

/* Waits up to timeout_ms for one event (negative waits forever, zero polls).
 * Returns 1 and sets *json on an event, 0 on timeout or after stop, -1 on error.
 * The string is UTF-8 and must be released with acfun_client_string_free. */
int acfun_client_next_event(acfun_client* client, char** json, int timeout_ms);

/* Runs one notification pass now. Returns 0 when accepted, -1 when the monitor is off. */
int acfun_client_poll(acfun_client* client);

/* Releases an event string. */
void acfun_client_string_free(char* json);

/* Stops the client and releases the handle. No call is valid afterwards. */
void acfun_client_destroy(acfun_client* client);

#ifdef __cplusplus
}
#endif
