#include "rf_status.h"

namespace capture
{
std::optional<std::string_view> RequestFilteringReason(unsigned short status, unsigned short substatus)
{
    if (status == 404)
    {
        switch (substatus)
        {
            case 5: return "url_sequence_denied";
            case 6: return "verb_denied";
            case 7: return "file_extension_denied";
            case 8: return "hidden_segment_denied";
            case 14: return "url_too_long";
            case 15: return "query_string_too_long";
            case 19: return "denied_by_filtering_rules";
            default: return std::nullopt;
        }
    }
    // headerLimits rejections are 431 on IIS (observed on the three lab sites, X-Limited run).
    if (status == 431) return "header_too_large";
    if (status == 413 && substatus == 1) return "content_length_too_large";
    return std::nullopt;
}
}
