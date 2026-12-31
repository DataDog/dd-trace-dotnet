#include "snapshot.h"
#include "pipeline_mode.h"
#include "rule_watch.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <http.h>

namespace capture
{
namespace
{
// Names in HTTP_HEADER_ID order (http.h).
const char* const kRequestNames[HttpHeaderRequestMaximum] = {
    "Cache-Control", "Connection", "Date", "Keep-Alive", "Pragma", "Trailer", "Transfer-Encoding", "Upgrade", "Via",
    "Warning", "Allow", "Content-Length", "Content-Type", "Content-Encoding", "Content-Language", "Content-Location",
    "Content-MD5", "Content-Range", "Expires", "Last-Modified", "Accept", "Accept-Charset", "Accept-Encoding",
    "Accept-Language", "Authorization", "Cookie", "Expect", "From", "Host", "If-Match", "If-Modified-Since",
    "If-None-Match", "If-Range", "If-Unmodified-Since", "Max-Forwards", "Proxy-Authorization", "Referer", "Range", "TE",
    "Translate", "User-Agent"};

// Response IDs reuse 0..19 of the general and entity headers, then the response-only names (http.h).
const char* const kResponseNames[HttpHeaderResponseMaximum] = {
    "Cache-Control", "Connection", "Date", "Keep-Alive", "Pragma", "Trailer", "Transfer-Encoding", "Upgrade", "Via",
    "Warning", "Allow", "Content-Length", "Content-Type", "Content-Encoding", "Content-Language", "Content-Location",
    "Content-MD5", "Content-Range", "Expires", "Last-Modified", "Accept-Ranges", "Age", "ETag", "Location",
    "Proxy-Authenticate", "Retry-After", "Server", "Set-Cookie", "Vary", "WWW-Authenticate"};

void Collect(const HTTP_KNOWN_HEADER* known, int knownCount, const char* const* names, USHORT unknownCount,
             const HTTP_UNKNOWN_HEADER* unknown, const std::vector<std::string>& mask, std::vector<HeaderEntry>* out)
{
    for (int i = 0; i < knownCount; i++)
    {
        if (known[i].RawValueLength == 0) continue;
        out->push_back(MakeHeader(names[i], std::string_view(known[i].pRawValue, known[i].RawValueLength), mask));
    }
    for (USHORT i = 0; i < unknownCount; i++)
    {
        out->push_back(MakeHeader(std::string_view(unknown[i].pName, unknown[i].NameLength),
                                  std::string_view(unknown[i].pRawValue, unknown[i].RawValueLength), mask));
    }
}

std::string Narrow(PCWSTR w)
{
    if (w == nullptr) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return {};
    std::string s(static_cast<size_t>(n - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, s.data(), n, nullptr, nullptr);
    return s;
}
}

CaptureSnapshot TakeSnapshot(IHttpContext* ctx, IHttpServer* server, const Rule& rule)
{
    IHttpRequest* req = ctx->GetRequest();
    const HTTP_REQUEST* raw = req->GetRawHttpRequest();
    CaptureSnapshot s;
    s.timestamp_ms = NowMs();
    s.rule_id = rule.rule_id;
    s.site_id = static_cast<int>(ctx->GetSite()->GetSiteId());
    s.app_pool = Narrow(server->GetAppPoolName());
    s.pipeline = PipelineMode(server);
    s.pid = GetCurrentProcessId();
    s.request_id = std::to_string(raw->RequestId);
    const char* method = req->GetHttpMethod();
    s.method = method ? method : "";
    if (raw->pRawUrl != nullptr) s.url.assign(raw->pRawUrl, raw->RawUrlLength);
    s.version = std::to_string(raw->Version.MajorVersion) + "." + std::to_string(raw->Version.MinorVersion);
    s.tls = raw->pSslInfo != nullptr;

    const SOCKADDR* remote = raw->Address.pRemoteAddress;
    if (remote != nullptr)
    {
        char buf[INET6_ADDRSTRLEN] = "";
        if (remote->sa_family == AF_INET)
        {
            const SOCKADDR_IN* a = reinterpret_cast<const SOCKADDR_IN*>(remote);
            InetNtopA(AF_INET, const_cast<IN_ADDR*>(&a->sin_addr), buf, sizeof(buf));
            s.client_port = ntohs(a->sin_port);
        }
        else if (remote->sa_family == AF_INET6)
        {
            const SOCKADDR_IN6* a = reinterpret_cast<const SOCKADDR_IN6*>(remote);
            InetNtopA(AF_INET6, const_cast<IN6_ADDR*>(&a->sin6_addr), buf, sizeof(buf));
            s.client_port = ntohs(a->sin6_port);
        }
        s.client_ip = buf;
    }

    Collect(raw->Headers.KnownHeaders, HttpHeaderRequestMaximum, kRequestNames, raw->Headers.UnknownHeaderCount,
            raw->Headers.pUnknownHeaders, rule.mask_headers, &s.headers);
    s.headers_total_bytes = HeadersTotalBytes(s.method, s.url, s.version, s.headers);
    return s;
}

CaptureOutcome TakeOutcome(IHttpContext* ctx, const Rule& rule)
{
    CaptureOutcome o;
    IHttpResponse* resp = ctx->GetResponse();
    resp->GetStatus(&o.status, &o.substatus);
    const HTTP_RESPONSE* raw = resp->GetRawHttpResponse();
    if (raw != nullptr)
    {
        Collect(raw->Headers.KnownHeaders, HttpHeaderResponseMaximum, kResponseNames, raw->Headers.UnknownHeaderCount,
                raw->Headers.pUnknownHeaders, rule.mask_headers, &o.response_headers);
    }
    return o;
}
}
