#include "breaking_line.h"

namespace capture
{
namespace
{
    bool IsMasked(std::string_view name, const std::vector<std::string>& mask_lower)
    {
        for (const auto& m : mask_lower)
        {
            if (m.size() != name.size()) continue;
            bool same = true;
            for (size_t i = 0; i < m.size() && same; i++)
            {
                char c = name[i];
                if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
                same = c == m[i];
            }
            if (same) return true;
        }
        return false;
    }

    bool IsToken(std::string_view name)
    {
        if (name.empty() || name.size() > 256) return false;
        for (char c : name)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      std::string_view("!#$%&'*+-.^_`|~").find(c) != std::string_view::npos;
            if (!ok) return false;
        }
        return true;
    }
} // namespace

BreakingHeader ParseBreakingLine(std::string_view raw, size_t value_cap, const std::vector<std::string>& mask_lower)
{
    BreakingHeader h;
    size_t end = raw.find_first_of("\r\n");
    if (end != std::string_view::npos) raw = raw.substr(0, end);
    size_t colon = raw.find(':');
    // Not "token:" (no colon, a space or a control character in the name, a pointer into the middle of a
    // line): nothing of it is reported, because masking works on the name and the name is not trustworthy.
    if (colon == std::string_view::npos || !IsToken(raw.substr(0, colon))) return h;
    std::string_view name = raw.substr(0, colon);
    std::string_view value = raw.substr(colon + 1);
    while (!value.empty() && (value.front() == ' ' || value.front() == '\t')) value.remove_prefix(1);
    h.valid = true;
    h.name = std::string(name);
    h.bytes_seen = value.size();
    h.masked = IsMasked(name, mask_lower);
    if (h.masked)
        h.value = "<masked>";
    else
        h.value = std::string(value.substr(0, value_cap));
    return h;
}
} // namespace capture
