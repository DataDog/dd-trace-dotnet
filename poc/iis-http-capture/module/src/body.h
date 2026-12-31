#pragma once
#include "core/record.h"
#include <httpserv.h>

namespace capture
{
// Reads the request body into the snapshot and puts the same bytes back with InsertEntityBody so
// handlers see the full, unchanged body. A body with a declared size above max_body_bytes, or a
// chunked body, is not read (body_skipped_over_cap) and stays untouched for the handler.
void ReadBody(IHttpContext* ctx, size_t max_body_bytes, CaptureSnapshot* snap);
}
