#pragma once
#include <httpserv.h>
namespace capture
{
// A child request (ExecuteRequest) shares the root's request ID. When a child finishes, its final
// status is remembered; the root's record then reports that status instead of its own, which can be
// stale (observed: an ASP.NET 404 reported as 200.0 by the root while the client and the IIS log say 404).
void RememberChildStatus(IHttpContext* child);
void ApplyChildStatus(IHttpContext* root, unsigned short* status, unsigned short* substatus);
}
