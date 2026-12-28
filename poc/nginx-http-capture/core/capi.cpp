#include "capi.h"
#include "breaking_line.h"
#include "filters.h"
#include "mask.h"
#include "reason.h"
#include "record_v4.h"
#include "rule.h"
#include <cstdlib>
#include <cstring>

struct ddc_rule
{
    capture::Rule rule;
    std::vector<std::string> mask;
};

namespace
{
std::string_view View(const char* p, size_t n)
{
    return p ? std::string_view(p, n) : std::string_view();
}
std::string Str(const char* p)
{
    return p ? std::string(p) : std::string();
}
} // namespace

extern "C"
{
    ddc_rule* ddc_rule_parse(const char* json, size_t len, char* err, size_t errcap)
    {
        try
        {
            std::string error;
            auto r = capture::ParseRule(View(json, len), &error);
            if (!r)
            {
                if (err && errcap)
                {
                    std::strncpy(err, error.c_str(), errcap - 1);
                    err[errcap - 1] = 0;
                }
                return nullptr;
            }
            auto* h = new ddc_rule{*r, capture::EffectiveMaskList(*r)};
            return h;
        }
        catch (...)
        {
            if (err && errcap)
            {
                std::strncpy(err, "exception", errcap - 1);
                err[errcap - 1] = 0;
            }
            return nullptr;
        }
    }

    void ddc_rule_free(ddc_rule* rule)
    {
        try
        {
            delete rule;
        }
        catch (...)
        {
        }
    }
    int ddc_rule_active(const ddc_rule* r, int64_t now_ms)
    {
        try
        {
            return r && capture::RuleActive(r->rule, now_ms) ? 1 : 0;
        }
        catch (...)
        {
            return 0;
        }
    }
    size_t ddc_rule_max_body_bytes(const ddc_rule* r)
    {
        return r ? (r->rule.max_body_bytes > 65536 ? 65536 : r->rule.max_body_bytes) : 0;
    }
    size_t ddc_rule_max_records(const ddc_rule* r)
    {
        return r ? r->rule.max_records : 0;
    }
    int ddc_rule_path_matches(const ddc_rule* r, const char* url, size_t len)
    {
        try
        {
            return r && capture::PathMatches(r->rule.path_prefix, View(url, len)) ? 1 : 0;
        }
        catch (...)
        {
            return 0;
        }
    }
    int ddc_rule_status_passes(const ddc_rule* r, int status)
    {
        return r && (status == 0 || capture::StatusPasses(r->rule.status_min, status)) ? 1 : 0;
    }
    int ddc_should_check_rule_file(int64_t now_ms, int64_t last_check_ms)
    {
        return capture::ShouldCheckRuleFile(now_ms, last_check_ms) ? 1 : 0;
    }
    int ddc_stamp_changed(const ddc_file_stamp* loaded, const ddc_file_stamp* now)
    {
        if (!loaded || !now) return 1;
        return loaded->mtime_sec != now->mtime_sec || loaded->mtime_nsec != now->mtime_nsec ||
                       loaded->inode != now->inode || loaded->size != now->size
                   ? 1
                   : 0;
    }

    int ddc_build_line(const ddc_rule* rule, const ddc_input* in, char** out, size_t* out_len)
    {
        try
        {
            if (!rule || !in || !out || !out_len) return 2;
            capture::SnapshotV4 s;
            s.timestamp_ms = in->timestamp_ms;
            s.rule_id = rule->rule.rule_id;
            s.server = Str(in->server);
            s.pid = in->pid;
            s.request_id = Str(in->request_id);
            s.connection = in->connection;
            s.connection_request = in->connection_request;
            s.h2_stream_id = in->h2_stream_id;
            s.client_ip = Str(in->client_ip);
            s.client_port = in->client_port;
            s.method = Str(in->method);
            s.url = Str(in->url);
            s.version = Str(in->version);
            s.tls = in->tls != 0;
            for (size_t i = 0; i < in->n_req_headers; i++)
            {
                const auto& h = in->req_headers[i];
                s.headers.push_back(
                    capture::MakeHeader(View(h.name, h.name_len), View(h.value, h.value_len), rule->mask));
            }
            s.headers_total_bytes = capture::HeadersTotalBytes(s.method, s.url, s.version, s.headers);

            capture::ReasonInputs ri;
            ri.status = in->status;
            ri.upstream_made = in->upstream_made != 0;
            ri.is_h2 = in->is_h2 != 0;
            ri.state_reading = in->state_reading != 0;
            ri.header_buffer_full = in->header_buffer_full != 0;
            ri.header_name_start_null = in->header_name_start_null != 0;

            if (in->breaking_raw)
            {
                ri.breaking_line_known = true;
                // The raw position is trustworthy only when the header buffer filled up (a size failure).
                auto b = capture::ParseBreakingLine(View(in->breaking_raw, in->breaking_raw_len), 8192, rule->mask);
                if (b.valid && in->header_buffer_full)
                {
                    capture::BreakingV4 bv;
                    bv.name = b.name;
                    bv.value = b.value;
                    bv.bytes_seen = b.bytes_seen;
                    bv.masked = b.masked;
                    s.breaking = bv;
                }
            }
            else if (in->breaking_h2_name)
            {
                std::string h2name(View(in->breaking_h2_name, in->breaking_h2_name_len));
                auto h2b = capture::ParseBreakingLine(h2name + ":", 0, rule->mask);
                // a name with a colon in it would parse as a shorter name, so the whole name must come back
                if (h2b.valid && h2b.name == h2name)
                {
                    capture::BreakingV4 bv;
                    bv.name = std::string(View(in->breaking_h2_name, in->breaking_h2_name_len));
                    auto probe = capture::MakeHeader(bv.name, "", rule->mask);
                    bv.masked = probe.masked;
                    s.breaking = bv;
                }
            }
            if (in->body_declared_size >= 0) s.body_declared_size = in->body_declared_size;
            size_t cap = ddc_rule_max_body_bytes(rule);
            size_t n = in->body_len > cap ? cap : in->body_len;
            s.body = std::string(View(in->body, n));
            s.body_cut_at_cap = in->body_cut_at_cap != 0 || in->body_len > cap;
            s.body_source = in->body_source ? in->body_source : "none";
            if (s.body.empty() && s.body_source != "none") s.body_source = "none";

            capture::OutcomeV4 o;
            o.status = in->status;
            auto rr = capture::ClassifyReason(ri);
            o.reason = std::string(rr.reason);
            o.rejected_by = std::string(rr.rejected_by);
            for (size_t i = 0; i < in->n_resp_headers; i++)
            {
                const auto& h = in->resp_headers[i];
                o.response_headers.push_back(
                    capture::MakeHeader(View(h.name, h.name_len), View(h.value, h.value_len), rule->mask));
            }
            std::string line = capture::BuildRecordLineV4(s, o, capture::kMaxLineBytes);
            if (line.empty()) return 1;
            char* p = static_cast<char*>(std::malloc(line.size()));
            if (!p) return 2;
            std::memcpy(p, line.data(), line.size());
            *out = p;
            *out_len = line.size();
            return 0;
        }
        catch (...)
        {
            return 2;
        }
    }

    void ddc_free(void* p)
    {
        std::free(p);
    }
}
