#pragma once
#include "core/record.h"
#include "core/rule.h"
#include <httpserv.h>

namespace capture
{
// Copies method, URL, version, TLS flag, client address, request ID and every header from the
// raw request. The body fields are filled by ReadBody.
CaptureSnapshot TakeSnapshot(IHttpContext* ctx, IHttpServer* server, const Rule& rule);
// Response status, substatus and response headers.
CaptureOutcome TakeOutcome(IHttpContext* ctx, const Rule& rule);
}
