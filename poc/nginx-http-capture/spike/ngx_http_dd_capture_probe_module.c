/*
 * Spike probe: logs what a module can see at post-read, in the request body
 * filter and in the log phase, for accepted and rejected requests.
 * Observes only; never changes the request.
 */
#include <ngx_config.h>
#include <ngx_core.h>
#include <ngx_http.h>
#include <ngx_http_v2.h>

static ngx_int_t ngx_http_dd_probe_init(ngx_conf_t* cf);
static ngx_int_t ngx_http_dd_probe_post_read(ngx_http_request_t* r);
static ngx_int_t ngx_http_dd_probe_log(ngx_http_request_t* r);
static ngx_int_t ngx_http_dd_probe_body_filter(ngx_http_request_t* r, ngx_chain_t* in);

static ngx_http_request_body_filter_pt next_body_filter;

static ngx_http_module_t ngx_http_dd_capture_probe_module_ctx = {
    NULL, ngx_http_dd_probe_init, NULL, NULL, NULL, NULL, NULL, NULL};

ngx_module_t ngx_http_dd_capture_probe_module = {NGX_MODULE_V1, &ngx_http_dd_capture_probe_module_ctx,
                                                 NULL,          NGX_HTTP_MODULE,
                                                 NULL,          NULL,
                                                 NULL,          NULL,
                                                 NULL,          NULL,
                                                 NULL,          NGX_MODULE_V1_PADDING};

static ngx_str_t probe_case(ngx_http_request_t* r)
{
    ngx_list_part_t* part;
    ngx_table_elt_t* h;
    ngx_uint_t i;
    ngx_str_t none = ngx_string("-");

    if (r->headers_in.headers.last == NULL)
    {
        return none;
    }
    part = &r->headers_in.headers.part;
    h = part->elts;
    for (i = 0; /* void */; i++)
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
        if (h[i].key.len == 11 && ngx_strncasecmp(h[i].key.data, (u_char*) "x-test-case", 11) == 0)
        {
            return h[i].value;
        }
    }
    return none;
}

static ngx_uint_t probe_nheaders(ngx_http_request_t* r)
{
    ngx_list_part_t* part;
    ngx_uint_t n = 0;

    if (r->headers_in.headers.last == NULL)
    {
        return 0;
    }
    for (part = &r->headers_in.headers.part; part; part = part->next)
    {
        n += part->nelts;
    }
    return n;
}

static const char* probe_proto(ngx_http_request_t* r)
{
    return r->stream ? "h2" : "h1";
}

static unsigned probe_lport(ngx_http_request_t* r)
{
    if (ngx_connection_local_sockaddr(r->connection, NULL, 0) != NGX_OK)
    {
        return 0;
    }
    return (unsigned) ngx_inet_get_port(r->connection->local_sockaddr);
}

static ngx_uint_t probe_sid(ngx_http_request_t* r)
{
    return (r->stream && r->stream->node) ? r->stream->node->id : 0;
}

static ngx_int_t ngx_http_dd_probe_post_read(ngx_http_request_t* r)
{
    size_t hdr_bytes = 0;
    ngx_str_t c = probe_case(r);

    if (r->header_in)
    {
        hdr_bytes = r->header_in->last - r->header_in->pos;
    }
    ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                  "ddprobe hook=post_read case=%V proto=%s sid=%ui method=%V uri=%V "
                  "nhdr=%ui cl=%O hdr_in_remaining=%uz port=%ud lport=%ud state=%ui",
                  &c, probe_proto(r), probe_sid(r), &r->method_name, &r->unparsed_uri, probe_nheaders(r),
                  r->headers_in.content_length_n, hdr_bytes, (unsigned) ngx_inet_get_port(r->connection->sockaddr),
                  probe_lport(r), (ngx_uint_t) r->http_state);
    return NGX_DECLINED;
}

static ngx_int_t ngx_http_dd_probe_body_filter(ngx_http_request_t* r, ngx_chain_t* in)
{
    ngx_chain_t* cl;
    off_t bytes = 0;
    ngx_uint_t bufs = 0, last = 0;
    ngx_str_t c = probe_case(r);

    for (cl = in; cl; cl = cl->next)
    {
        bufs++;
        if (ngx_buf_in_memory(cl->buf))
        {
            bytes += ngx_buf_size(cl->buf);
        }
        if (cl->buf->last_buf)
        {
            last = 1;
        }
    }
    ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                  "ddprobe hook=body case=%V proto=%s sid=%ui bufs=%ui bytes=%O last=%ui "
                  "port=%ud lport=%ud",
                  &c, probe_proto(r), probe_sid(r), bufs, bytes, last,
                  (unsigned) ngx_inet_get_port(r->connection->sockaddr), probe_lport(r));
    return next_body_filter(r, in);
}

static ngx_int_t ngx_http_dd_probe_log(ngx_http_request_t* r)
{
    ngx_uint_t status;
    ngx_str_t c = probe_case(r);
    u_char *p, *brk = NULL;
    size_t brk_len = 0, hdr_len = 0, hdr_end_off = 0;
    ngx_http_v2_connection_t* h2c;
    ngx_str_t h2name = ngx_null_string;
    ngx_uint_t state_stream_match = 0;

    /* the $status variable logic (ngx_http_variables.c) */
    if (r->err_status)
    {
        status = r->err_status;
    }
    else if (r->headers_out.status)
    {
        status = r->headers_out.status;
    }
    else if (r->http_version == NGX_HTTP_VERSION_9)
    {
        status = 9;
    }
    else
    {
        status = 0;
    }

    if (r->header_in && r->header_name_start && r->header_name_start >= r->header_in->start &&
        r->header_name_start <= r->header_in->end)
    {
        brk = r->header_name_start;
        brk_len = (size_t) (r->header_in->end - brk);
        hdr_len = (size_t) (r->header_in->last - r->header_in->start);
        hdr_end_off = (size_t) (r->header_in->end - r->header_in->start);
    }
    else if (r->header_in)
    {
        hdr_len = (size_t) (r->header_in->last - r->header_in->start);
        hdr_end_off = (size_t) (r->header_in->end - r->header_in->start);
    }

    ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                  "ddprobe hook=log case=%V proto=%s sid=%ui status=%ui err_status=%ui "
                  "out_status=%ui nhdr=%ui cl=%O method=%V uri=%V has_ctx_hdrs=%ui "
                  "hdr_in_len=%uz hdr_in_cap=%uz brk_len=%uz port=%ud lport=%ud state=%ui",
                  &c, probe_proto(r), probe_sid(r), status, r->err_status, r->headers_out.status, probe_nheaders(r),
                  r->headers_in.content_length_n, &r->method_name, &r->unparsed_uri,
                  (ngx_uint_t) (r->headers_in.headers.last != NULL), hdr_len, hdr_end_off, brk_len,
                  (unsigned) ngx_inet_get_port(r->connection->sockaddr), probe_lport(r), (ngx_uint_t) r->http_state);

    if (brk)
    {
        /* breaking line: first 120 bytes, non-printables replaced */
        u_char tmp[121];
        size_t n = brk_len < 120 ? brk_len : 120, i;

        for (i = 0; i < n; i++)
        {
            p = brk + i;
            tmp[i] = (*p >= 0x20 && *p < 0x7f) ? *p : '.';
        }
        ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                      "ddprobe hook=log case=%V port=%ud breaking_line_head=\"%*s\"", &c,
                      (unsigned) ngx_inet_get_port(r->connection->sockaddr), n, tmp);
    }

    if (r->stream && r->stream->connection)
    {
        h2c = r->stream->connection;
        state_stream_match = (h2c->state.stream == r->stream);
        h2name = h2c->state.header.name;
        if (h2name.len > 0 && h2name.data != NULL)
        {
            size_t n = h2name.len < 60 ? h2name.len : 60;
            ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                          "ddprobe hook=log case=%V proto=h2 sid=%ui state_stream_match=%ui "
                          "state_header_name_len=%uz state_header_name=\"%*s\" "
                          "state_header_value_len=%uz port=%ud",
                          &c, probe_sid(r), state_stream_match, h2name.len, n, h2name.data, h2c->state.header.value.len,
                          (unsigned) ngx_inet_get_port(r->connection->sockaddr));
        }
        else
        {
            ngx_log_error(NGX_LOG_NOTICE, r->connection->log, 0,
                          "ddprobe hook=log case=%V proto=h2 sid=%ui state_stream_match=%ui "
                          "state_header_name=none port=%ud",
                          &c, probe_sid(r), state_stream_match, (unsigned) ngx_inet_get_port(r->connection->sockaddr));
        }
    }
    return NGX_OK;
}

static ngx_int_t ngx_http_dd_probe_init(ngx_conf_t* cf)
{
    ngx_http_handler_pt* h;
    ngx_http_core_main_conf_t* cmcf;

    cmcf = ngx_http_conf_get_module_main_conf(cf, ngx_http_core_module);

    h = ngx_array_push(&cmcf->phases[NGX_HTTP_POST_READ_PHASE].handlers);
    if (h == NULL)
    {
        return NGX_ERROR;
    }
    *h = ngx_http_dd_probe_post_read;

    h = ngx_array_push(&cmcf->phases[NGX_HTTP_LOG_PHASE].handlers);
    if (h == NULL)
    {
        return NGX_ERROR;
    }
    *h = ngx_http_dd_probe_log;

    next_body_filter = ngx_http_top_request_body_filter;
    ngx_http_top_request_body_filter = ngx_http_dd_probe_body_filter;
    return NGX_OK;
}
