#pragma once
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace capture
{
struct Rule
{
    std::string rule_id;
    bool enabled = true;
    std::optional<int64_t> expires_at_ms;   // UTC, milliseconds since the Unix epoch
    std::string path_prefix = "/";
    int status_min = 0;
    size_t max_body_bytes = 65536;          // never above 65536
    size_t max_records = 1000;
    std::vector<std::string> mask_headers = {"authorization", "cookie", "set-cookie", "proxy-authorization"}; // lower case
};

// Parses the rule file. Returns nothing (and sets *error) for invalid JSON or an invalid field:
// a missing or invalid file means capture is off.
std::optional<Rule> ParseRule(std::string_view json, std::string* error);

// enabled and not expired at now_ms.
bool RuleActive(const Rule& rule, int64_t now_ms);

// Reload decision: reload when the file's modification time changed and at least 2 s passed
// since the last check. Times are in milliseconds.
bool ShouldCheckRuleFile(int64_t now_ms, int64_t last_check_ms);
bool ShouldReloadRule(int64_t file_mtime_ms, int64_t loaded_mtime_ms);

// "YYYY-MM-DDTHH:MM:SS[.fff]Z" <-> milliseconds since the Unix epoch.
std::optional<int64_t> ParseIsoUtc(std::string_view text);
std::string FormatIsoUtc(int64_t ms);
}
