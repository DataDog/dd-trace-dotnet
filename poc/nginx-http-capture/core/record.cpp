#include "record.h"
#include "json.h"
#include "rf_status.h"
#include "rule.h"
#include "sha256.h"
#include "utf8.h"

namespace capture
{
namespace
{
bool EqualsLower(std::string_view name, const std::string& lower)
{
    if (name.size() != lower.size()) return false;
    for (size_t i = 0; i < name.size(); i++)
    {
        char c = name[i];
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        if (c != lower[i]) return false;
    }
    return true;
}

void AppendStr(std::string& out, std::string_view s)
{
    out += '"';
    out += JsonEscape(s);
    out += '"';
}

// Header values are text; make sure they are valid UTF-8 before they go into JSON.
void AppendHeaders(std::string& out, const std::vector<HeaderEntry>& headers, bool* truncated)
{
    out += '[';
    size_t used = 0;
    bool first = true;
    *truncated = false;
    for (const auto& h : headers)
    {
        size_t cost = h.name.size() + h.value.size();
        if (used + cost > kMaxHeaderBytes) { *truncated = true; break; }
        used += cost;
        if (!first) out += ',';
        first = false;
        bool lossy = false;
        out += "{\"name\":";
        AppendStr(out, DecodeUtf8Lossy(h.name, &lossy));
        out += ",\"value\":";
        AppendStr(out, DecodeUtf8Lossy(h.value, &lossy));
        out += ",\"size\":" + std::to_string(h.size);
        if (h.masked) out += ",\"masked\":true";
        out += '}';
    }
    out += ']';
}

std::string Build(const CaptureSnapshot& s, const CaptureOutcome& o, bool include_body)
{
    std::string out;
    out.reserve(1024 + s.body.size() * 2);
    // path without the query string for the message
    std::string path = s.url.substr(0, s.url.find('?'));
    std::string message = "http capture: " + s.method + " " + path + " -> " + std::to_string(o.status);

    auto reason = RequestFilteringReason(o.status, o.substatus);

    out += "{\"message\":";
    AppendStr(out, message);
    out += ",\"timestamp\":\"" + FormatIsoUtc(s.timestamp_ms) + "\"";
    out += ",\"capture\":{\"schema\":\"poc.v3\",\"source\":\"iis-module\",\"rule_id\":";
    AppendStr(out, s.rule_id);
    out += ",\"site_id\":" + std::to_string(s.site_id) + ",\"app_pool\":";
    AppendStr(out, s.app_pool);
    out += ",\"pipeline\":";
    AppendStr(out, s.pipeline);
    out += ",\"pid\":" + std::to_string(s.pid) + ",\"request_id\":";
    AppendStr(out, s.request_id);
    if (reason)
    {
        out += ",\"rejected_by\":\"request_filtering\",\"reason\":";
        AppendStr(out, *reason);
    }
    else
    {
        out += ",\"rejected_by\":null,\"reason\":null";
    }
    out += "},\"network\":{\"client\":{\"ip\":";
    AppendStr(out, s.client_ip);
    out += ",\"port\":" + std::to_string(s.client_port) + "}}";

    out += ",\"http\":{\"method\":";
    AppendStr(out, s.method);
    out += ",\"url\":";
    bool lossy = false;
    AppendStr(out, DecodeUtf8Lossy(s.url, &lossy));
    out += ",\"version\":";
    AppendStr(out, s.version);
    out += std::string(",\"tls\":") + (s.tls ? "true" : "false");
    out += ",\"status_code\":" + std::to_string(o.status) + ",\"substatus\":" + std::to_string(o.substatus);

    bool truncated = false;
    out += ",\"request\":{\"headers\":";
    AppendHeaders(out, s.headers, &truncated);
    out += ",\"headers_total_bytes\":" + std::to_string(s.headers_total_bytes);
    out += std::string(",\"headers_truncated\":") + (truncated ? "true" : "false");

    size_t captured = s.body.size() > kMaxBodyBytes ? kMaxBodyBytes : s.body.size();
    std::string_view raw(s.body.data(), captured);
    bool body_lossy = false;
    out += ",\"body\":";
    if (include_body && !s.body_skipped_over_cap)
        AppendStr(out, DecodeUtf8Lossy(raw, &body_lossy));
    else
        out += "\"\"";
    out += ",\"body_declared_size\":";
    out += s.body_declared_size ? std::to_string(*s.body_declared_size) : "null";
    out += ",\"body_captured_size\":" + std::to_string(s.body_skipped_over_cap ? 0 : captured);
    bool cut = s.body_skipped_over_cap || s.body_cut_at_cap || (s.body_declared_size && static_cast<int64_t>(captured) < *s.body_declared_size);
    out += std::string(",\"body_truncated\":") + (cut ? "true" : "false");
    out += std::string(",\"body_lossy_utf8\":") + (body_lossy ? "true" : "false");
    out += ",\"body_sha256\":";
    if (s.body_skipped_over_cap || captured == 0) out += "null";
    else AppendStr(out, Sha256Hex(raw));
    if (s.body_skipped_over_cap) out += ",\"body_skipped\":\"over_cap\"";
    if (!include_body && !s.body_skipped_over_cap && captured > 0) out += ",\"body_dropped\":\"line_too_large\"";
    out += "},\"response\":{\"headers\":";
    AppendHeaders(out, o.response_headers, &truncated);
    out += "}}}\n";
    return out;
}
}

HeaderEntry MakeHeader(std::string_view name, std::string_view value, const std::vector<std::string>& mask_lower)
{
    HeaderEntry h;
    h.name = std::string(name);
    h.size = value.size();
    for (const auto& m : mask_lower)
    {
        if (EqualsLower(name, m)) { h.masked = true; break; }
    }
    h.value = h.masked ? std::string("<masked>") : std::string(value);
    return h;
}

size_t HeadersTotalBytes(std::string_view method, std::string_view url, std::string_view version,
                         const std::vector<HeaderEntry>& headers)
{
    size_t total = method.size() + 1 + url.size() + 1 + 5 /* "HTTP/" */ + version.size() + 2;
    for (const auto& h : headers) total += h.name.size() + 2 + h.size + 2;
    return total + 2;
}

std::string BuildRecordLine(const CaptureSnapshot& snap, const CaptureOutcome& outcome, size_t max_line_bytes)
{
    std::string line = Build(snap, outcome, true);
    if (line.size() <= max_line_bytes) return line;
    line = Build(snap, outcome, false);
    return line.size() <= max_line_bytes ? line : std::string();
}
}
