#include "record_v4.h"
#include "json.h"
#include "rule.h"
#include "sha256.h"
#include "utf8.h"

namespace capture
{
namespace
{
    void AppendStr(std::string& out, std::string_view s)
    {
        out += '"';
        out += JsonEscape(s);
        out += '"';
    }

    void AppendText(std::string& out, std::string_view s)
    {
        bool lossy = false;
        AppendStr(out, DecodeUtf8Lossy(s, &lossy));
    }

    void AppendHeaders(std::string& out, const std::vector<HeaderEntry>& headers)
    {
        out += '[';
        size_t used = 0;
        bool first = true;
        for (const auto& h : headers)
        {
            size_t cost = h.name.size() + h.value.size();
            if (used + cost > kMaxHeaderBytes) break;
            used += cost;
            if (!first) out += ',';
            first = false;
            out += "{\"name\":";
            AppendText(out, h.name);
            out += ",\"value\":";
            AppendText(out, h.value);
            out += ",\"size\":" + std::to_string(h.size);
            if (h.masked) out += ",\"masked\":true";
            out += '}';
        }
        out += ']';
    }

    bool HeadersCut(const std::vector<HeaderEntry>& headers)
    {
        size_t used = 0;
        for (const auto& h : headers)
        {
            used += h.name.size() + h.value.size();
            if (used > kMaxHeaderBytes) return true;
        }
        return false;
    }

    std::string Build(const SnapshotV4& s, const OutcomeV4& o, bool include_body)
    {
        std::string out;
        out.reserve(1024 + s.body.size() * 2);
        std::string path = s.url.substr(0, s.url.find('?'));
        std::string message =
            "http capture: " + s.method + " " + path + " -> " + (o.status ? std::to_string(o.status) : "none");

        out += "{\"message\":";
        AppendText(out, message);
        out += ",\"timestamp\":\"" + FormatIsoUtc(s.timestamp_ms) + "\"";
        out += ",\"capture\":{\"schema\":\"poc.v4\",\"source\":\"nginx-module\",\"rule_id\":";
        AppendText(out, s.rule_id);
        out += ",\"server\":";
        AppendText(out, s.server);
        out += ",\"pid\":" + std::to_string(s.pid) + ",\"request_id\":";
        AppendText(out, s.request_id);
        out += ",\"connection\":" + std::to_string(s.connection);
        out += ",\"connection_request\":" + std::to_string(s.connection_request);
        out += ",\"h2_stream_id\":" + (s.h2_stream_id >= 0 ? std::to_string(s.h2_stream_id) : std::string("null"));
        if (!o.reason.empty())
        {
            out += ",\"rejected_by\":";
            AppendStr(out, o.rejected_by);
            out += ",\"reason\":";
            AppendStr(out, o.reason);
        }
        else
        {
            out += ",\"rejected_by\":null,\"reason\":null";
        }
        out += "},\"network\":{\"client\":{\"ip\":";
        AppendText(out, s.client_ip);
        out += ",\"port\":" + std::to_string(s.client_port) + "}}";

        out += ",\"http\":{\"method\":";
        AppendText(out, s.method);
        out += ",\"url\":";
        AppendText(out, s.url);
        out += ",\"version\":";
        AppendStr(out, s.version);
        out += std::string(",\"tls\":") + (s.tls ? "true" : "false");
        out += ",\"status_code\":" + (o.status ? std::to_string(o.status) : std::string("null"));

        out += ",\"request\":{\"headers\":";
        AppendHeaders(out, s.headers);
        out += ",\"headers_total_bytes\":" + std::to_string(s.headers_total_bytes);
        out += std::string(",\"headers_truncated\":") + (HeadersCut(s.headers) ? "true" : "false");
        if (s.breaking)
        {
            const auto& b = *s.breaking;
            out += ",\"breaking_header\":{\"name\":";
            AppendText(out, b.name);
            out += ",\"value\":";
            if (b.value)
                AppendText(out, *b.value);
            else
                out += "null";
            out += ",\"bytes_seen\":" + (b.bytes_seen ? std::to_string(*b.bytes_seen) : std::string("null"));
            out += std::string(",\"masked\":") + (b.masked ? "true" : "false") + "}";
        }

        size_t captured = s.body.size() > kMaxBodyBytes ? kMaxBodyBytes : s.body.size();
        std::string_view raw(s.body.data(), captured);
        bool body_lossy = false;
        out += ",\"body\":";
        if (include_body)
            AppendStr(out, DecodeUtf8Lossy(raw, &body_lossy));
        else
            out += "\"\"";
        if (!include_body) DecodeUtf8Lossy(raw, &body_lossy);
        out += ",\"body_declared_size\":";
        out += s.body_declared_size ? std::to_string(*s.body_declared_size) : "null";
        out += ",\"body_captured_size\":" + std::to_string(captured);
        bool cut =
            s.body_cut_at_cap || (s.body_declared_size && static_cast<int64_t>(captured) < *s.body_declared_size);
        out += ",\"body_source\":";
        AppendStr(out, s.body_source);
        out += std::string(",\"body_truncated\":") + (cut ? "true" : "false");
        out += std::string(",\"body_lossy_utf8\":") + (body_lossy ? "true" : "false");
        out += ",\"body_sha256\":";
        if (captured == 0)
            out += "null";
        else
            AppendStr(out, Sha256Hex(raw));
        if (!include_body && captured > 0) out += ",\"body_dropped\":\"line_too_large\"";
        out += "},\"response\":{\"headers\":";
        AppendHeaders(out, o.response_headers);
        out += "}}}\n";
        return out;
    }
} // namespace

std::string BuildRecordLineV4(const SnapshotV4& snap, const OutcomeV4& outcome, size_t max_line_bytes)
{
    std::string line = Build(snap, outcome, true);
    if (line.size() <= max_line_bytes) return line;
    line = Build(snap, outcome, false);
    return line.size() <= max_line_bytes ? line : std::string();
}
} // namespace capture
