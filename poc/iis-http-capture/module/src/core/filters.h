#pragma once
#include <string_view>

namespace capture
{
// True when the request path (the raw URL without its query string) starts with the rule's
// path prefix. ASCII case-insensitive; "/" matches everything.
bool PathMatches(std::string_view path_prefix, std::string_view raw_url);
// True when the response status is at least the rule's status_min (0 matches everything).
bool StatusPasses(int status_min, int status);
}
