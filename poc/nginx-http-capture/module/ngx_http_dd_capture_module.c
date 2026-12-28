/*
 * ngx_http_dd_capture_module: on-demand HTTP payload capture (POC).
 *
 * Writes one poc.v4 JSON line per captured request: headers, the first 64 KiB of the body, and for
 * requests NGINX rejects itself (413, header too large) the reason. Observes only: it never reads
 * from the client, never finalizes a request and never changes a response.
 *
 * Hooks: post-read phase (context, bytes that arrived with the headers), request body filter
 * (body bytes), log phase (the record). The record builder is a C++ core behind capi.h.
 */
#include <ngx_config.h>
#include <ngx_core.h>
#include <ngx_http.h>
#include <ngx_http_v2.h>

#include "capi.h"

#define DD_CAPTURE_BODY_CAP 65536
#define DD_CAPTURE_MAX_FILE_BYTES (100 * 1024 * 1024)
#define DD_CAPTURE_RULE_MAX 1048576
#define DD_CAPTURE_H2_NAME_MAX 1024

/* error kinds: each is logged once per worker */
#define DD_ERR_RULE_STAT 0x01
#define DD_ERR_RULE_READ 0x02
#define DD_ERR_RULE_INVALID 0x04
#define DD_ERR_OPEN 0x08
#define DD_ERR_WRITE 0x10
#define DD_ERR_BUILD 0x20
#define DD_ERR_ALLOC 0x40

typedef struct
{
    ngx_str_t rule_file;
    ngx_str_t output_dir;
} dd_capture_main_conf_t;

typedef struct
{
    u_char* body;
    size_t body_len;
    u_char* with_headers;
    size_t with_headers_len;
    off_t content_length; /* as declared; NGINX lowers r->headers_in.content_length_n while it drains a body */
    unsigned body_cut : 1;
} dd_capture_ctx_t;

static ngx_int_t ngx_http_dd_capture_init(ngx_conf_t* cf);
static void* ngx_http_dd_capture_create_main_conf(ngx_conf_t* cf);
static ngx_int_t ngx_http_dd_capture_init_process(ngx_cycle_t* cycle);
static void ngx_http_dd_capture_exit_process(ngx_cycle_t* cycle);
static ngx_int_t ngx_http_dd_capture_post_read(ngx_http_request_t* r);
static ngx_int_t ngx_http_dd_capture_body_filter(ngx_http_request_t* r, ngx_chain_t* in);
static ngx_int_t ngx_http_dd_capture_log(ngx_http_request_t* r);

static ngx_command_t ngx_http_dd_capture_commands[] = {
    {ngx_string("dd_capture_rule_file"), NGX_HTTP_MAIN_CONF | NGX_CONF_TAKE1, ngx_conf_set_str_slot,
     NGX_HTTP_MAIN_CONF_OFFSET, offsetof(dd_capture_main_conf_t, rule_file), NULL},
    {ngx_string("dd_capture_output_dir"), NGX_HTTP_MAIN_CONF | NGX_CONF_TAKE1, ngx_conf_set_str_slot,
     NGX_HTTP_MAIN_CONF_OFFSET, offsetof(dd_capture_main_conf_t, output_dir), NULL},
    ngx_null_command};

static ngx_http_module_t ngx_http_dd_capture_module_ctx = {
    NULL, ngx_http_dd_capture_init, ngx_http_dd_capture_create_main_conf, NULL, NULL, NULL, NULL, NULL};

ngx_module_t ngx_http_dd_capture_module = {NGX_MODULE_V1,
                                           &ngx_http_dd_capture_module_ctx,
                                           ngx_http_dd_capture_commands,
                                           NGX_HTTP_MODULE,
                                           NULL,
                                           NULL,
                                           ngx_http_dd_capture_init_process,
                                           NULL,
                                           NULL,
                                           ngx_http_dd_capture_exit_process,
                                           NULL,
                                           NGX_MODULE_V1_PADDING};

static ngx_http_request_body_filter_pt ngx_http_dd_capture_next_body_filter;
static ngx_int_t dd_request_id_index = NGX_ERROR;

/* per worker state */
static ddc_rule* dd_rule;
static ddc_file_stamp dd_rule_stamp; /* of the rule file as last read: time to the nanosecond, inode, size */
static ngx_flag_t dd_rule_have_stamp;
static int64_t dd_last_check_ms;
static ngx_uint_t dd_records;
static ngx_fd_t dd_fd = NGX_INVALID_FILE;
static off_t dd_file_bytes;
static ngx_uint_t dd_errors_logged;

static ngx_flag_t dd_once(ngx_log_t* log, ngx_uint_t kind, const char* what)
{
    if (dd_errors_logged & kind)
    {
        return 0;
    }
    dd_errors_logged |= kind;
    ngx_log_error(NGX_LOG_ERR, log, ngx_errno, "dd_capture: %s (reported once per worker)", what);
    return 1;
}

static int64_t dd_now_ms(void)
{
    struct timeval tv;

    ngx_gettimeofday(&tv);
    return (int64_t) tv.tv_sec * 1000 + tv.tv_usec / 1000;
}

static void* ngx_http_dd_capture_create_main_conf(ngx_conf_t* cf)
{
    return ngx_pcalloc(cf->pool, sizeof(dd_capture_main_conf_t));
}

/* ---- rule: re-checked at most every 2 s per worker, on the file's modification time ---- */

static void dd_rule_reload(ngx_log_t* log, ngx_str_t* path, const ddc_file_stamp* stamp)
{
    ngx_fd_t fd;
    u_char* buf;
    ssize_t n;
    char err[200];
    ddc_rule* rule;

    if (dd_rule)
    {
        ddc_rule_free(dd_rule);
        dd_rule = NULL;
    }
    dd_rule_stamp = *stamp;
    dd_rule_have_stamp = 1;
    dd_records = 0;

    fd = ngx_open_file(path->data, NGX_FILE_RDONLY, NGX_FILE_OPEN, 0);
    if (fd == NGX_INVALID_FILE)
    {
        dd_once(log, DD_ERR_RULE_READ, "cannot open the rule file, capture is off");
        return;
    }
    buf = ngx_alloc(DD_CAPTURE_RULE_MAX, log);
    if (buf == NULL)
    {
        ngx_close_file(fd);
        return;
    }
    n = ngx_read_fd(fd, buf, DD_CAPTURE_RULE_MAX);
    ngx_close_file(fd);
    if (n < 0)
    {
        ngx_free(buf);
        dd_once(log, DD_ERR_RULE_READ, "cannot read the rule file, capture is off");
        return;
    }
    err[0] = 0;
    rule = ddc_rule_parse((const char*) buf, (size_t) n, err, sizeof(err));
    ngx_free(buf);
    if (rule == NULL)
    {
        if (dd_once(log, DD_ERR_RULE_INVALID, "the rule file is invalid, capture is off"))
        {
            ngx_log_error(NGX_LOG_ERR, log, 0, "dd_capture: rule error: %s", err);
        }
        return;
    }
    dd_rule = rule;
}

/* The active rule, or NULL when capture is off. */
static ddc_rule* dd_current_rule(ngx_http_request_t* r)
{
    dd_capture_main_conf_t* mcf;
    ngx_file_info_t fi;
    int64_t now;
    ddc_file_stamp stamp;
    u_char path[NGX_MAX_PATH];

    mcf = ngx_http_get_module_main_conf(r, ngx_http_dd_capture_module);
    if (mcf == NULL || mcf->rule_file.len == 0 || mcf->rule_file.len >= NGX_MAX_PATH)
    {
        return NULL;
    }
    now = dd_now_ms();
    if (ddc_should_check_rule_file(now, dd_last_check_ms))
    {
        dd_last_check_ms = now;
        ngx_cpystrn(path, mcf->rule_file.data, mcf->rule_file.len + 1);
        if (ngx_file_info(path, &fi) == NGX_FILE_ERROR)
        {
            if (dd_rule)
            {
                ddc_rule_free(dd_rule);
                dd_rule = NULL;
            }
            dd_rule_have_stamp = 0;
            dd_once(r->connection->log, DD_ERR_RULE_STAT, "rule file not found, capture is off");
            return NULL;
        }
        /*
         * Seconds are not enough: a rule switched on and off within one second has the same modification
         * time in seconds. Compare the time to the nanosecond, the inode (the scripts rename a temporary
         * file onto the path) and the size.
         */
        stamp.mtime_sec = (int64_t) ngx_file_mtime(&fi);
        stamp.mtime_nsec = (int64_t) fi.st_mtim.tv_nsec;
        stamp.inode = (uint64_t) ngx_file_uniq(&fi);
        stamp.size = (int64_t) ngx_file_size(&fi);
        if (!dd_rule_have_stamp || ddc_stamp_changed(&dd_rule_stamp, &stamp))
        {
            dd_rule_reload(r->connection->log, &mcf->rule_file, &stamp);
        }
    }
    if (dd_rule && ddc_rule_active(dd_rule, now))
    {
        return dd_rule;
    }
    return NULL;
}

/* ---- process hooks and output ---- */

static ngx_int_t ngx_http_dd_capture_init_process(ngx_cycle_t* cycle)
{
    dd_capture_main_conf_t* mcf;
    u_char* name;

    dd_rule = NULL;
    dd_rule_have_stamp = 0;
    dd_last_check_ms = 0;
    dd_records = 0;
    dd_file_bytes = 0;
    dd_errors_logged = 0;
    dd_fd = NGX_INVALID_FILE;

    mcf = ngx_http_cycle_get_module_main_conf(cycle, ngx_http_dd_capture_module);
    if (mcf == NULL || mcf->output_dir.len == 0 || mcf->rule_file.len == 0)
    {
        return NGX_OK;
    }
    name = ngx_pnalloc(cycle->pool, mcf->output_dir.len + 40);
    if (name == NULL)
    {
        return NGX_OK;
    }
    ngx_sprintf(name, "%V/captures-%P.jsonl%Z", &mcf->output_dir, ngx_pid);
    dd_fd = ngx_open_file(name, NGX_FILE_APPEND, NGX_FILE_CREATE_OR_OPEN, NGX_FILE_DEFAULT_ACCESS);
    if (dd_fd == NGX_INVALID_FILE)
    {
        /* fail open: no records from this worker */
        dd_once(cycle->log, DD_ERR_OPEN, "cannot open the output file, records from this worker are dropped");
        return NGX_OK;
    }
    return NGX_OK;
}

static void ngx_http_dd_capture_exit_process(ngx_cycle_t* cycle)
{
    if (dd_fd != NGX_INVALID_FILE)
    {
        ngx_close_file(dd_fd);
        dd_fd = NGX_INVALID_FILE;
    }
    if (dd_rule)
    {
        ddc_rule_free(dd_rule);
        dd_rule = NULL;
    }
}

/* ---- helpers ---- */

static char* dd_cstr(ngx_pool_t* pool, ngx_str_t* s)
{
    char* p;

    p = ngx_pnalloc(pool, s->len + 1);
    if (p == NULL)
    {
        return NULL;
    }
    if (s->len)
    {
        ngx_memcpy(p, s->data, s->len);
    }
    p[s->len] = 0;
    return p;
}

static ngx_uint_t dd_list_count(ngx_list_t* l)
{
    ngx_list_part_t* part;
    ngx_uint_t n = 0;

    if (l->last == NULL)
    {
        return 0;
    }
    for (part = &l->part; part; part = part->next)
    {
        n += part->nelts;
    }
    return n;
}

/* Copies the live entries of a header table into an array (extra slots for appended entries). */
static ddc_hdr* dd_headers(ngx_http_request_t* r, ngx_list_t* l, ngx_uint_t extra, size_t* count)
{
    ngx_list_part_t* part;
    ngx_table_elt_t* h;
    ngx_uint_t i, n;
    ddc_hdr* out;

    *count = 0;
    n = dd_list_count(l);
    /* ngx_palloc, not ngx_pnalloc: the array holds pointers and size_t, so it must be aligned */
    out = ngx_palloc(r->pool, (n + extra + 1) * sizeof(ddc_hdr));
    if (out == NULL)
    {
        return NULL;
    }
    if (l->last == NULL)
    {
        return out;
    }
    part = &l->part;
    h = part->elts;
    for (i = 0;; i++)
    {
        if (i >= part->nelts)
        {
            if (part->next == NULL)
            {
                break;
            }
            part = part->next;
            h = part->elts;
            i = 0;
        }
        if (h[i].hash == 0 || h[i].key.len == 0)
        {
            continue;
        }
        out[*count].name = (const char*) h[i].key.data;
        out[*count].name_len = h[i].key.len;
        out[*count].value = (const char*) h[i].value.data;
        out[*count].value_len = h[i].value.len;
        (*count)++;
    }
    return out;
}

/* The $status logic (ngx_http_variables.c). 0: no status (HTTP/2 stream closed mid-headers). */
static ngx_uint_t dd_status(ngx_http_request_t* r)
{
    if (r->err_status)
    {
        return r->err_status;
    }
    if (r->headers_out.status)
    {
        return r->headers_out.status;
    }
    if (r->http_version == NGX_HTTP_VERSION_9)
    {
        return 9;
    }
    return 0;
}

static const char* dd_version(ngx_http_request_t* r)
{
    if (r->stream)
    {
        return "2.0";
    }
    switch (r->http_version)
    {
        case NGX_HTTP_VERSION_11:
            return "1.1";
        case NGX_HTTP_VERSION_10:
            return "1.0";
        default:
            return "0.9";
    }
}

static ngx_str_t dd_request_id(ngx_http_request_t* r)
{
    ngx_http_variable_value_t* v;
    ngx_str_t s = ngx_null_string;

    if (dd_request_id_index == NGX_ERROR)
    {
        return s;
    }
    v = ngx_http_get_indexed_variable(r, (ngx_uint_t) dd_request_id_index);
    if (v == NULL || v->not_found || v->len == 0)
    {
        return s;
    }
    s.data = v->data;
    s.len = v->len;
    return s;
}

/* ---- post-read: decide, and keep the bytes that arrived with the headers ---- */

static ngx_int_t ngx_http_dd_capture_post_read(ngx_http_request_t* r)
{
    ddc_rule* rule;
    dd_capture_ctx_t* ctx;
    size_t n;

    if (r != r->main)
    {
        return NGX_DECLINED;
    }
    rule = dd_current_rule(r);
    if (rule == NULL)
    {
        return NGX_DECLINED;
    }
    if (!ddc_rule_path_matches(rule, (const char*) r->unparsed_uri.data, r->unparsed_uri.len))
    {
        return NGX_DECLINED;
    }
    ctx = ngx_pcalloc(r->pool, sizeof(dd_capture_ctx_t));
    if (ctx == NULL)
    {
        dd_once(r->connection->log, DD_ERR_ALLOC, "out of memory, request not captured");
        return NGX_DECLINED;
    }
    ngx_http_set_ctx(r, ctx, ngx_http_dd_capture_module);
    ctx->content_length = r->headers_in.content_length_n;

    /* HTTP/1.1 with Content-Length: the body bytes already in the header buffer */
    if (r->stream == NULL && r->header_in != NULL && r->headers_in.content_length_n > 0 &&
        r->header_in->last > r->header_in->pos)
    {
        n = (size_t) (r->header_in->last - r->header_in->pos);
        if ((off_t) n > r->headers_in.content_length_n)
        {
            n = (size_t) r->headers_in.content_length_n;
        }
        if (n > DD_CAPTURE_BODY_CAP)
        {
            n = DD_CAPTURE_BODY_CAP;
        }
        ctx->with_headers = ngx_pnalloc(r->pool, n);
        if (ctx->with_headers != NULL)
        {
            ngx_memcpy(ctx->with_headers, r->header_in->pos, n);
            ctx->with_headers_len = n;
        }
        else
        {
            dd_once(r->connection->log, DD_ERR_ALLOC, "out of memory, body bytes sent with the headers not captured");
        }
    }
    return NGX_DECLINED;
}

/* ---- request body filter: copy the in-memory bytes up to the cap, pass the chain on unchanged ---- */

static ngx_int_t ngx_http_dd_capture_body_filter(ngx_http_request_t* r, ngx_chain_t* in)
{
    dd_capture_ctx_t* ctx;
    ngx_chain_t* cl;
    size_t size, room;

    ctx = ngx_http_get_module_ctx(r, ngx_http_dd_capture_module);
    if (ctx != NULL)
    {
        for (cl = in; cl; cl = cl->next)
        {
            if (cl->buf == NULL || !ngx_buf_in_memory(cl->buf))
            {
                continue;
            }
            size = (size_t) ngx_buf_size(cl->buf);
            if (size == 0)
            {
                continue;
            }
            if (ctx->body == NULL)
            {
                ctx->body = ngx_pnalloc(r->pool, DD_CAPTURE_BODY_CAP);
                if (ctx->body == NULL)
                {
                    dd_once(r->connection->log, DD_ERR_ALLOC, "out of memory, body not captured");
                    break;
                }
            }
            room = DD_CAPTURE_BODY_CAP - ctx->body_len;
            if (size > room)
            {
                ngx_memcpy(ctx->body + ctx->body_len, cl->buf->pos, room);
                ctx->body_len += room;
                ctx->body_cut = 1;
            }
            else
            {
                ngx_memcpy(ctx->body + ctx->body_len, cl->buf->pos, size);
                ctx->body_len += size;
            }
        }
    }
    return ngx_http_dd_capture_next_body_filter(r, in);
}

/* ---- log phase: build the record ---- */

static void dd_write_line(ngx_log_t* log, ddc_rule* rule, char* line, size_t len)
{
    ssize_t n;

    if (dd_fd == NGX_INVALID_FILE)
    {
        return;
    }
    if (dd_records >= ddc_rule_max_records(rule) || dd_file_bytes + (off_t) len > DD_CAPTURE_MAX_FILE_BYTES)
    {
        return;
    }
    n = ngx_write_fd(dd_fd, line, len);
    if (n < 0 || (size_t) n != len)
    {
        dd_once(log, DD_ERR_WRITE, "cannot write a record, dropped");
        return;
    }
    dd_records++;
    dd_file_bytes += (off_t) len;
}

static ngx_int_t ngx_http_dd_capture_log(ngx_http_request_t* r)
{
    ddc_rule* rule;
    dd_capture_ctx_t* ctx;
    ddc_input in;
    ngx_uint_t status;
    ngx_str_t reqid, ip;
    ngx_connection_t* c;
    size_t n_req = 0, n_resp = 0;
    ddc_hdr *req, *resp;
    char* line = NULL;
    size_t line_len = 0;
    int rc;
    ngx_uint_t reading;
    ngx_http_v2_connection_t* h2c;
    ngx_str_t method, url;
    ngx_str_t ctype = ngx_string("Content-Type");
    ngx_str_t clength = ngx_string("Content-Length");
    u_char* clen_buf;

    if (r != r->main)
    {
        return NGX_OK;
    }
    ctx = ngx_http_get_module_ctx(r, ngx_http_dd_capture_module);
    reading = (r->http_state == NGX_HTTP_READING_REQUEST_STATE);

    /* No context: only a request rejected while its headers were read is recorded here. */
    if (ctx == NULL && !reading)
    {
        return NGX_OK;
    }
    rule = dd_current_rule(r);
    if (rule == NULL)
    {
        return NGX_OK;
    }
    /*
     * A request line that never parsed, or a header table that was never set up. This guard also keeps the HTTP/2
     * read below safe: NGINX never resets h2c->state.header between header blocks, so a stream closed before its
     * first field would otherwise read a name that lives in the pool of an earlier, already destroyed stream.
     * Do not remove it.
     */
    if (r->method_name.len == 0 || r->headers_in.headers.last == NULL)
    {
        return NGX_OK;
    }

    c = r->connection;
    status = dd_status(r);
    url = r->unparsed_uri;
    if (url.len == 0)
    {
        url.data = (u_char*) "/";
        url.len = 1;
    }
    if (ctx == NULL && !ddc_rule_path_matches(rule, (const char*) url.data, url.len))
    {
        return NGX_OK;
    }
    if (!ddc_rule_status_passes(rule, (int) status))
    {
        return NGX_OK;
    }

    ngx_memzero(&in, sizeof(in));
    reqid = dd_request_id(r);
    ip = c->addr_text;
    method = r->method_name;
    req = dd_headers(r, &r->headers_in.headers, 0, &n_req);
    resp = dd_headers(r, &r->headers_out.headers, 2, &n_resp);
    if (req == NULL || resp == NULL)
    {
        dd_once(c->log, DD_ERR_ALLOC, "out of memory, record dropped");
        return NGX_OK;
    }
    /* Content-Type and Content-Length are not in headers_out.headers */
    if (r->headers_out.content_type.len)
    {
        resp[n_resp].name = (const char*) ctype.data;
        resp[n_resp].name_len = ctype.len;
        resp[n_resp].value = (const char*) r->headers_out.content_type.data;
        resp[n_resp].value_len = r->headers_out.content_type.len;
        n_resp++;
    }
    if (r->headers_out.content_length_n >= 0)
    {
        clen_buf = ngx_pnalloc(r->pool, NGX_OFF_T_LEN);
        if (clen_buf != NULL)
        {
            resp[n_resp].name = (const char*) clength.data;
            resp[n_resp].name_len = clength.len;
            resp[n_resp].value = (const char*) clen_buf;
            resp[n_resp].value_len = (size_t) (ngx_sprintf(clen_buf, "%O", r->headers_out.content_length_n) - clen_buf);
            n_resp++;
        }
    }

    in.timestamp_ms = dd_now_ms();
    in.server = "nginx/" NGINX_VERSION;
    in.pid = (unsigned long) ngx_pid;
    in.request_id = dd_cstr(r->pool, &reqid);
    in.connection = (int64_t) c->number;
    in.connection_request = (int64_t) c->requests;
    in.h2_stream_id = (r->stream && r->stream->node) ? (int64_t) r->stream->node->id : -1;
    in.client_ip = dd_cstr(r->pool, &ip);
    in.client_port = (int) ngx_inet_get_port(c->sockaddr);
    in.method = dd_cstr(r->pool, &method);
    in.url = dd_cstr(r->pool, &url);
    in.version = dd_version(r);
#if (NGX_HTTP_SSL)
    in.tls = c->ssl != NULL;
#endif
    in.req_headers = req;
    in.n_req_headers = n_req;
    in.status = (int) status;
    in.resp_headers = resp;
    in.n_resp_headers = n_resp;
    in.is_h2 = r->stream != NULL;
    in.state_reading = reading;
    /* r->upstream exists as soon as the proxy handler runs; upstream_states only once a request was started */
    in.upstream_made = r->upstream_states != NULL;
    in.body_declared_size = -1;
    if (ctx != NULL && ctx->content_length >= 0)
    {
        in.body_declared_size = (int64_t) ctx->content_length;
    }
    else if (ctx == NULL && r->headers_in.content_length_n >= 0)
    {
        in.body_declared_size = (int64_t) r->headers_in.content_length_n;
    }
    in.body_source = "none";

    if (in.client_ip == NULL || in.method == NULL || in.url == NULL)
    {
        dd_once(c->log, DD_ERR_ALLOC, "out of memory, record dropped");
        return NGX_OK;
    }

    if (ctx != NULL)
    {
        if (ctx->body_len > 0)
        {
            in.body = (const char*) ctx->body;
            in.body_len = ctx->body_len;
            in.body_cut_at_cap = ctx->body_cut;
            in.body_source = "body_filter";
        }
        else if (status == NGX_HTTP_REQUEST_ENTITY_TOO_LARGE && ctx->with_headers_len > 0)
        {
            in.body = (const char*) ctx->with_headers;
            in.body_len = ctx->with_headers_len;
            in.body_source = "with_headers";
        }
    }

    /*
     * Rejected while the headers were read (spike: r->http_state is still "reading"). Outside this state
     * header_name_start is stale and the HTTP/2 parser state holds the last header of an earlier request.
     */
    if (reading)
    {
        if (r->stream == NULL)
        {
            if (r->header_in != NULL)
            {
                in.header_buffer_full = r->header_in->last == r->header_in->end;
                in.header_name_start_null = r->header_name_start == NULL;
                if (r->header_name_start != NULL && r->header_name_start >= r->header_in->start &&
                    r->header_name_start <= r->header_in->last)
                {
                    in.breaking_raw = (const char*) r->header_name_start;
                    in.breaking_raw_len = (size_t) (r->header_in->last - r->header_name_start);
                }
            }
        }
        else if (r->stream->connection != NULL)
        {
            h2c = r->stream->connection;
            /* parse_name is set while a field name is being read: state.header.name is then the previous field's */
            if (!h2c->state.parse_name && h2c->state.header.name.data != NULL && h2c->state.header.name.len > 0 &&
                h2c->state.header.name.len <= DD_CAPTURE_H2_NAME_MAX)
            {
                in.breaking_h2_name = (const char*) h2c->state.header.name.data;
                in.breaking_h2_name_len = h2c->state.header.name.len;
            }
        }
    }

    rc = ddc_build_line(rule, &in, &line, &line_len);
    if (rc != 0)
    {
        dd_once(c->log, DD_ERR_BUILD,
                rc == 1 ? "record does not fit the line limit, dropped" : "cannot build a record, dropped");
        return NGX_OK;
    }
    dd_write_line(c->log, rule, line, line_len);
    ddc_free(line);
    return NGX_OK;
}

static ngx_int_t ngx_http_dd_capture_init(ngx_conf_t* cf)
{
    ngx_http_handler_pt* h;
    ngx_http_core_main_conf_t* cmcf;
    ngx_str_t name = ngx_string("request_id");

    cmcf = ngx_http_conf_get_module_main_conf(cf, ngx_http_core_module);

    h = ngx_array_push(&cmcf->phases[NGX_HTTP_POST_READ_PHASE].handlers);
    if (h == NULL)
    {
        return NGX_ERROR;
    }
    *h = ngx_http_dd_capture_post_read;

    h = ngx_array_push(&cmcf->phases[NGX_HTTP_LOG_PHASE].handlers);
    if (h == NULL)
    {
        return NGX_ERROR;
    }
    *h = ngx_http_dd_capture_log;

    ngx_http_dd_capture_next_body_filter = ngx_http_top_request_body_filter;
    ngx_http_top_request_body_filter = ngx_http_dd_capture_body_filter;

    dd_request_id_index = ngx_http_get_variable_index(cf, &name);
    return NGX_OK;
}
