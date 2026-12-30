#pragma once
#include <optional>
#include <string_view>

namespace capture
{
// Maps an IIS Request Filtering status and substatus to a short reason, or nothing when
// the pair is not a Request Filtering rejection.
std::optional<std::string_view> RequestFilteringReason(unsigned short status, unsigned short substatus);
}
