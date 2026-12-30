#pragma once
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace capture
{
constexpr size_t kMaxBodyBytes = 65536;
constexpr size_t kMaxHeaderBytes = 65536;
constexpr size_t kMaxLineBytes = 800000;

struct HeaderEntry
{
    std::string name;
    std::string value;   // already "<masked>" when masked
    size_t size = 0;     // byte size of the original value
    bool masked = false;
};

// Builds a header entry; the value is replaced by "<masked>" (size kept) when the lower-case
// name is in mask_lower (a list of lower-case names).
HeaderEntry MakeHeader(std::string_view name, std::string_view value, const std::vector<std::string>& mask_lower);

// Request line plus every header line as rebuilt from the parsed request:
// "<method> <url> HTTP/<version>\r\n" + "<name>: <value>\r\n" ... + "\r\n".
size_t HeadersTotalBytes(std::string_view method, std::string_view url, std::string_view version,
                         const std::vector<HeaderEntry>& headers);

struct CaptureSnapshot
{
    int64_t timestamp_ms = 0;
    std::string rule_id;
    int site_id = 0;
    std::string app_pool;
    std::string pipeline;          // "classic", "integrated" or "unknown"
    unsigned long pid = 0;
    std::string request_id;
    std::string client_ip;
    int client_port = 0;
    std::string method;
    std::string url;
    std::string version;           // "1.1"
    bool tls = false;
    std::vector<HeaderEntry> headers;
    size_t headers_total_bytes = 0;
    std::optional<int64_t> body_declared_size;  // nullopt: chunked
    std::string body;              // raw captured bytes
    bool body_skipped_over_cap = false;   // nothing was read
    bool body_cut_at_cap = false;         // read up to the cap, more follows
};

struct CaptureOutcome
{
    unsigned short status = 0;
    unsigned short substatus = 0;
    std::vector<HeaderEntry> response_headers;
};

// One JSON line ending with '\n'. When the line would exceed max_line_bytes the body is
// dropped and "body_dropped":"line_too_large" is set. Header lists are cut at 64 KiB
// (headers_truncated). Returns an empty string if even that does not fit.
std::string BuildRecordLine(const CaptureSnapshot& snap, const CaptureOutcome& outcome, size_t max_line_bytes);
}
