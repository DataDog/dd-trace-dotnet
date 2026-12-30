#include "body.h"
#include "eventlog.h"

namespace capture
{
void ReadBody(IHttpContext* ctx, size_t max_body_bytes, CaptureSnapshot* snap)
{
    IHttpRequest* req = ctx->GetRequest();
    DWORD remaining = req->GetRemainingEntityBytes();
    if (remaining == 0)
    {
        snap->body_declared_size = 0;
        return;
    }
    const bool chunked = remaining == 0xFFFFFFFFu; // no declared length
    snap->body_declared_size = chunked ? std::nullopt : std::optional<int64_t>(static_cast<int64_t>(remaining));
    if (max_body_bytes == 0)
    {
        snap->body_skipped_over_cap = true;
        return;
    }

    // Read up to cap + 1 bytes: the extra byte shows whether the body goes on. Everything read is put
    // back with InsertEntityBody, so the handler sees the inserted bytes followed by the unread rest.
    const DWORD want = chunked ? static_cast<DWORD>(max_body_bytes + 1)
                               : static_cast<DWORD>(remaining > max_body_bytes ? max_body_bytes + 1 : remaining);
    void* buf = ctx->AllocateRequestMemory(want); // freed by IIS at the end of the request
    if (buf == nullptr)
    {
        snap->body_skipped_over_cap = true; // nothing read: the handler is unaffected
        ReportErrorOnce("body_alloc", "DatadogHttpCapture: request memory allocation failed; the body is not captured.");
        return;
    }
    DWORD got = 0;
    while (got < want)
    {
        DWORD n = 0;
        BOOL pending = FALSE;
        HRESULT hr = req->ReadEntityBody(static_cast<char*>(buf) + got, want - got, FALSE, &n, &pending);
        if (FAILED(hr) || n == 0) break;
        got += n;
    }
    if (got > 0)
    {
        // Put back exactly what was consumed, even after a short read.
        if (FAILED(req->InsertEntityBody(buf, got)))
        {
            ReportErrorOnce("body_insert", "DatadogHttpCapture: putting the request body back failed.");
        }
        const DWORD keep = got > max_body_bytes ? static_cast<DWORD>(max_body_bytes) : got;
        snap->body.assign(static_cast<const char*>(buf), keep);
        snap->body_cut_at_cap = got > max_body_bytes;
    }
}
}
