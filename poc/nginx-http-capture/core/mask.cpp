#include "mask.h"
#include <algorithm>

namespace capture
{
std::vector<std::string> EffectiveMaskList(const Rule& rule)
{
    std::vector<std::string> out = {"authorization", "proxy-authorization", "cookie", "set-cookie"};
    for (const auto& n : rule.mask_headers)
    {
        std::string lower = n;
        for (auto& c : lower)
        {
            if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        }
        if (std::find(out.begin(), out.end(), lower) == out.end()) out.push_back(lower);
    }
    return out;
}
} // namespace capture
