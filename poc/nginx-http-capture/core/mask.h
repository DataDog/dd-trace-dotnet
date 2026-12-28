#pragma once
#include "rule.h"
#include <string>
#include <vector>

namespace capture
{
// Lower-case names to mask: the built-ins (authorization, proxy-authorization, cookie, set-cookie)
// plus the rule's mask_headers. On IIS a rule's list replaces the built-ins; here it adds to them.
std::vector<std::string> EffectiveMaskList(const Rule& rule);
} // namespace capture
