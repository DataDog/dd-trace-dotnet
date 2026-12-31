#include "probe.h"
#include <cstdio>
#include <cstring>

namespace
{
CRITICAL_SECTION g_lock;
HANDLE g_file = INVALID_HANDLE_VALUE;
INIT_ONCE g_once = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK InitOnce(PINIT_ONCE, PVOID, PVOID*)
{
    InitializeCriticalSection(&g_lock);
    CreateDirectoryW(L"C:\\ProgramData\\Datadog", nullptr);
    CreateDirectoryW(L"C:\\ProgramData\\Datadog\\HttpCapture", nullptr);
    g_file = CreateFileW(L"C:\\ProgramData\\Datadog\\HttpCapture\\probe.log", FILE_APPEND_DATA,
                         FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS,
                         FILE_ATTRIBUTE_NORMAL, nullptr);
    return TRUE;
}
}

namespace probe
{
void Line(const char* notification, IHttpContext* ctx, const char* extra)
{
    InitOnceExecuteOnce(&g_once, InitOnce, nullptr, nullptr);
    if (g_file == INVALID_HANDLE_VALUE) return;

    SYSTEMTIME t;
    GetSystemTime(&t);
    char url[300] = "";
    unsigned long long id = 0;
    if (ctx != nullptr)
    {
        HTTP_REQUEST* raw = ctx->GetRequest()->GetRawHttpRequest();
        id = raw->RequestId;
        if (raw->pRawUrl != nullptr)
        {
            size_t n = raw->RawUrlLength < sizeof(url) - 1 ? raw->RawUrlLength : sizeof(url) - 1;
            memcpy(url, raw->pRawUrl, n);
            url[n] = 0;
        }
    }
    char buf[900];
    int len = _snprintf_s(buf, sizeof(buf), _TRUNCATE,
        "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ pid=%lu tid=%lu %-18s id=%llu url=%s %s\r\n",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds,
        GetCurrentProcessId(), GetCurrentThreadId(), notification, id, url, extra ? extra : "");
    if (len <= 0) return;
    EnterCriticalSection(&g_lock);
    DWORD written = 0;
    WriteFile(g_file, buf, static_cast<DWORD>(len), &written, nullptr);
    LeaveCriticalSection(&g_lock);
}

unsigned long HeaderBytes(IHttpContext* ctx)
{
    const HTTP_REQUEST* raw = ctx->GetRequest()->GetRawHttpRequest();
    unsigned long total = 0;
    for (int i = 0; i < HttpHeaderRequestMaximum; i++)
    {
        // name length is not stored for known headers; count value only here (probe approximation)
        total += raw->Headers.KnownHeaders[i].RawValueLength;
    }
    for (USHORT i = 0; i < raw->Headers.UnknownHeaderCount; i++)
    {
        total += raw->Headers.pUnknownHeaders[i].NameLength + raw->Headers.pUnknownHeaders[i].RawValueLength;
    }
    return total;
}

void StatusText(IHttpContext* ctx, char* out, size_t outSize)
{
    USHORT status = 0, sub = 0;
    ctx->GetResponse()->GetStatus(&status, &sub);
    _snprintf_s(out, outSize, _TRUNCATE, "status=%u.%u", status, sub);
}

void ProbeBody(IHttpContext* ctx, char* out, size_t outSize)
{
    IHttpRequest* req = ctx->GetRequest();
    DWORD remaining = req->GetRemainingEntityBytes();
    const DWORD cap = 64 * 1024;
    if (remaining == 0 || remaining > cap)
    {
        _snprintf_s(out, outSize, _TRUNCATE, "body_declared=%lu body_read=skipped", remaining);
        return;
    }
    void* buf = ctx->AllocateRequestMemory(remaining);
    if (buf == nullptr)
    {
        _snprintf_s(out, outSize, _TRUNCATE, "body_declared=%lu body_read=alloc_failed", remaining);
        return;
    }
    DWORD got = 0;
    HRESULT hr = S_OK;
    int reads = 0;
    while (got < remaining)
    {
        DWORD n = 0;
        BOOL pending = FALSE;
        hr = req->ReadEntityBody(static_cast<char*>(buf) + got, remaining - got, FALSE, &n, &pending);
        if (FAILED(hr) || n == 0) break;
        got += n;
        reads++;
    }
    HRESULT hr2 = S_OK;
    if (got > 0) hr2 = req->InsertEntityBody(buf, got);
    _snprintf_s(out, outSize, _TRUNCATE, "body_declared=%lu body_read=%lu reads=%d read_hr=0x%08lx insert_hr=0x%08lx",
                remaining, got, reads, static_cast<unsigned long>(hr), static_cast<unsigned long>(hr2));
}
}
