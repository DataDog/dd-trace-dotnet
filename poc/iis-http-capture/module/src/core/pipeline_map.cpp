#include "pipeline_map.h"

namespace capture
{
namespace
{
std::string Lower(std::string s)
{
    for (char& c : s) if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
std::string Trim(const std::string& s)
{
    size_t b = s.find_first_not_of(" \t\r");
    if (b == std::string::npos) return {};
    size_t e = s.find_last_not_of(" \t\r");
    return s.substr(b, e - b + 1);
}
}

std::string PipelineModeFromMap(const std::string& text, const std::string& pool)
{
    if (pool.empty()) return "unknown";
    size_t pos = 0;
    while (pos <= text.size())
    {
        size_t nl = text.find('\n', pos);
        std::string line = Trim(text.substr(pos, nl == std::string::npos ? std::string::npos : nl - pos));
        pos = nl == std::string::npos ? text.size() + 1 : nl + 1;
        size_t eq = line.find('=');
        if (eq == std::string::npos || line[0] == '#') continue;
        if (Lower(Trim(line.substr(0, eq))) != Lower(pool)) continue;
        std::string mode = Lower(Trim(line.substr(eq + 1)));
        if (mode == "classic" || mode == "integrated") return mode;
    }
    return "unknown";
}
}
