#include "filters.h"

namespace capture
{
namespace
{
char Lc(char c) { return (c >= 'A' && c <= 'Z') ? static_cast<char>(c - 'A' + 'a') : c; }
}

bool PathMatches(std::string_view prefix, std::string_view raw_url)
{
    std::string_view path = raw_url.substr(0, raw_url.find('?'));
    if (prefix.size() > path.size()) return false;
    for (size_t i = 0; i < prefix.size(); i++)
        if (Lc(prefix[i]) != Lc(path[i])) return false;
    return true;
}

bool StatusPasses(int status_min, int status) { return status >= status_min; }
}
