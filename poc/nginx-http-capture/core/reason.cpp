#include "reason.h"

namespace capture
{
ReasonResult ClassifyReason(const ReasonInputs& in)
{
    if (in.upstream_made) return {};
    if (in.status == 413) return {"body_too_large", "nginx"};
    if (in.is_h2 && in.status == 0 && in.state_reading) return {"h2_headers_incomplete", "nginx"};
    if (!in.is_h2 && in.status == 400 && in.state_reading && in.header_buffer_full)
    {
        if (in.breaking_line_known) return {"header_line_too_large", "nginx"};
        if (in.header_name_start_null) return {"header_section_too_large", "nginx"};
    }
    if (in.status == 400) return {"bad_request", "nginx"};
    return {};
}
} // namespace capture
