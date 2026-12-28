/* C interface of the capture core, called by the NGINX module. Every function catches every
 * C++ exception and returns an error code (0 is success unless stated otherwise). */
#ifndef DDC_CAPI_H
#define DDC_CAPI_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

    typedef struct ddc_rule ddc_rule;

    /* Parses a rule file's bytes. NULL and a message in err (NUL-terminated) when invalid. */
    ddc_rule* ddc_rule_parse(const char* json, size_t len, char* err, size_t errcap);
    void ddc_rule_free(ddc_rule* rule);
    int ddc_rule_active(const ddc_rule* rule, int64_t now_ms); /* 1 active */
    size_t ddc_rule_max_body_bytes(const ddc_rule* rule);      /* at most 65536 */
    size_t ddc_rule_max_records(const ddc_rule* rule);
    int ddc_rule_path_matches(const ddc_rule* rule, const char* url, size_t len); /* 1 match */
    int ddc_rule_status_passes(const ddc_rule* rule, int status);                 /* status 0 (none) passes */
    int ddc_should_check_rule_file(int64_t now_ms, int64_t last_check_ms);        /* 1 check */

    /* Identity of a rule file as last read: modification time to the nanosecond, inode and size. A rule written
     * and replaced within one second (or by a rename that reuses the inode) must still be seen as changed. */
    typedef struct
    {
        int64_t mtime_sec;
        int64_t mtime_nsec;
        uint64_t inode;
        int64_t size;
    } ddc_file_stamp;
    int ddc_stamp_changed(const ddc_file_stamp* loaded, const ddc_file_stamp* now); /* 1 changed */

    typedef struct
    {
        const char* name;
        size_t name_len;
        const char* value;
        size_t value_len;
    } ddc_hdr;

    typedef struct
    {
        int64_t timestamp_ms;
        const char* server;
        unsigned long pid;
        const char* request_id;
        int64_t connection;
        int64_t connection_request;
        int64_t h2_stream_id; /* -1: HTTP/1.1 */
        const char* client_ip;
        int client_port;
        const char* method;
        const char* url;
        const char* version; /* "1.1", "2.0" */
        int tls;
        const ddc_hdr* req_headers;
        size_t n_req_headers;
        /* breaking header: HTTP/1.1 raw line bytes, or HTTP/2 name only */
        const char* breaking_raw; /* NULL: none */
        size_t breaking_raw_len;
        const char* breaking_h2_name; /* NULL: none */
        size_t breaking_h2_name_len;
        int64_t body_declared_size; /* -1: unknown (null) */
        const char* body;
        size_t body_len;
        int body_cut_at_cap;
        const char* body_source; /* body_filter, with_headers, none */
        int status;              /* 0: none */
        const ddc_hdr* resp_headers;
        size_t n_resp_headers;
        /* reason inputs */
        int upstream_made;
        int is_h2;
        int state_reading;
        int header_buffer_full;
        int header_name_start_null;
    } ddc_input;

    /* Builds one poc.v4 line. On success *out is malloc'd (free with ddc_free) and *out_len set.
     * Returns 0 ok, 1 line does not fit, 2 error. */
    int ddc_build_line(const ddc_rule* rule, const ddc_input* in, char** out, size_t* out_len);
    void ddc_free(void* p);

#ifdef __cplusplus
}
#endif
#endif
