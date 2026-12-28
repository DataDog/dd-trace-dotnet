#pragma once
#include <cstddef>
#include <string>
#include <string_view>
#include <vector>

namespace capture
{
struct BreakingHeader
{
    std::string name;
    std::string value;     // at most value_cap bytes; "<masked>" when masked
    size_t bytes_seen = 0; // bytes of the value present in the raw line
    bool masked = false;
    // The line is "token: value" (name is a header token of at most 256 bytes, a colon follows it directly).
    // Anything else is not a header NGINX understood, so its bytes must not be reported.
    bool valid = false;
};

// Parses the raw bytes of the header line NGINX was reading when it gave up: "Name: value...".
// The line ends at the first CR or LF. Only a "token: value" line is valid; anything else is reported as nothing.
BreakingHeader ParseBreakingLine(std::string_view raw, size_t value_cap, const std::vector<std::string>& mask_lower);
} // namespace capture
