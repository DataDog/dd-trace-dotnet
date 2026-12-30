#pragma once
// Pipeline-order probe: one line per IIS notification, appended to probe.log.
#include <httpserv.h>

namespace probe
{
// Writes "<utc> <notification> id=<RequestId> url=<raw url> <extra>" to probe.log.
void Line(const char* notification, IHttpContext* ctx, const char* extra);
// Reads the request body (up to max bytes) and puts it back; returns a description for the log.
void ProbeBody(IHttpContext* ctx, char* out, size_t outSize);
// Request header bytes (names, values and separators as received).
unsigned long HeaderBytes(IHttpContext* ctx);
// Status and substatus of the response as it stands now.
void StatusText(IHttpContext* ctx, char* out, size_t outSize);
}
