#pragma once
#include "record.h"
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace capture
{
struct BreakingV4
{
    std::string name;
    std::optional<std::string> value; // nullopt on HTTP/2
    std::optional<size_t> bytes_seen; // nullopt on HTTP/2
    bool masked = false;
};

struct SnapshotV4
{
    int64_t timestamp_ms = 0;
    std::string rule_id;
    std::string server; // "nginx/1.30.9"
    unsigned long pid = 0;
    std::string request_id;
    int64_t connection = 0;
    int64_t connection_request = 0;
    int64_t h2_stream_id = -1; // -1: HTTP/1.1 (null)
    std::string client_ip;
    int client_port = 0;
    std::string method;
    std::string url;
    std::string version; // "1.1" or "2.0"
    bool tls = false;
    std::vector<HeaderEntry> headers;
    size_t headers_total_bytes = 0;
    std::optional<BreakingV4> breaking;
    std::optional<int64_t> body_declared_size;
    std::string body; // captured bytes, already cut at the cap
    bool body_cut_at_cap = false;
    std::string body_source = "none"; // body_filter, with_headers, none
};

struct OutcomeV4
{
    int status = 0;          // 0: null
    std::string reason;      // empty: null
    std::string rejected_by; // empty: null
    std::vector<HeaderEntry> response_headers;
};

// One poc.v4 JSON line ending with '\n'. Over max_line_bytes the body is dropped (body_dropped:
// "line_too_large"); an empty string if even that does not fit.
std::string BuildRecordLineV4(const SnapshotV4& snap, const OutcomeV4& outcome, size_t max_line_bytes);
} // namespace capture
