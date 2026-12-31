// DatadogHttpCapture: IIS native module (POC).
// Default build: captures requests while the rule file is active. Build with -Probe for the
// pipeline-order probe instead.
#include <httpserv.h>
#include <cstdio>
#include <memory>
#include <new>
#include <optional>
#include "probe.h"
#include "body.h"
#include "core/filters.h"
#include "core/record.h"
#include "eventlog.h"
#include "rule_watch.h"
#include "child_status.h"
#include "snapshot.h"
#include "writer.h"

namespace
{
IHttpServer* g_server = nullptr;

#ifndef CAPTURE_PROBE
class CaptureModule : public CHttpModule
{
public:
    // First in the pipeline: copy the request (and its body) before Request Filtering can reject it.
    REQUEST_NOTIFICATION_STATUS OnBeginRequest(IHttpContext* ctx, IHttpEventProvider*) override
    {
        try
        {
            // A child request (ExecuteRequest, e.g. an error page or a transfer) shares the parent's
            // request ID: only the original request is captured.
            if (ctx->GetParentContext() != nullptr)
            {
                if (capture::CurrentRule()) child_ = true; // no rule active: nothing to remember
                return RQ_NOTIFICATION_CONTINUE;
            }
            rule_ = capture::CurrentRule();
            if (!rule_) return RQ_NOTIFICATION_CONTINUE;
            {
                const HTTP_REQUEST* raw = ctx->GetRequest()->GetRawHttpRequest();
                std::string_view url(raw->pRawUrl ? raw->pRawUrl : "", raw->pRawUrl ? raw->RawUrlLength : 0);
                if (!capture::PathMatches(rule_->path_prefix, url)) { rule_.reset(); return RQ_NOTIFICATION_CONTINUE; } // no snapshot
            }
            snap_ = capture::TakeSnapshot(ctx, g_server, *rule_);
            capture::ReadBody(ctx, rule_->max_body_bytes, &*snap_);
        }
        catch (...)
        {
            snap_.reset();
            capture::ReportErrorOnce("begin_request", "DatadogHttpCapture: an error occurred while copying a request; the record is dropped.");
        }
        return RQ_NOTIFICATION_CONTINUE;
    }

    REQUEST_NOTIFICATION_STATUS OnLogRequest(IHttpContext* ctx, IHttpEventProvider*) override
    {
        try
        {
            if (child_) capture::RememberChildStatus(ctx); // the root record uses the child's final status
            if (snap_ && rule_)
            {
                capture::CaptureOutcome outcome = capture::TakeOutcome(ctx, *rule_);
                capture::ApplyChildStatus(ctx, &outcome.status, &outcome.substatus);
                if (!capture::StatusPasses(rule_->status_min, outcome.status) || !capture::TryCountRecord(*rule_)) { snap_.reset(); return RQ_NOTIFICATION_CONTINUE; }
                std::string line = capture::BuildRecordLine(*snap_, outcome, capture::kMaxLineBytes);
                if (!line.empty()) capture::WriteLine(line);
            }
        }
        catch (...)
        {
            capture::ReportErrorOnce("log_request", "DatadogHttpCapture: an error occurred while writing a record; the record is dropped.");
        }
        snap_.reset();
        return RQ_NOTIFICATION_CONTINUE;
    }

private:
    std::shared_ptr<const capture::Rule> rule_;
    std::optional<capture::CaptureSnapshot> snap_;
    bool child_ = false;
};
#else
class CaptureModule : public CHttpModule
{
public:
    REQUEST_NOTIFICATION_STATUS OnBeginRequest(IHttpContext* ctx, IHttpEventProvider*) override
    {
        char body[200], hdr[260];
        probe::ProbeBody(ctx, body, sizeof(body));
        _snprintf_s(hdr, sizeof(hdr), _TRUNCATE, "header_bytes=%lu %s", probe::HeaderBytes(ctx), body);
        char st[40];
        probe::StatusText(ctx, st, sizeof(st));
        char extra[320];
        _snprintf_s(extra, sizeof(extra), _TRUNCATE, "%s %s", st, hdr);
        probe::Line("RQ_BEGIN_REQUEST", ctx, extra);
        return RQ_NOTIFICATION_CONTINUE;
    }
    REQUEST_NOTIFICATION_STATUS OnSendResponse(IHttpContext* ctx, ISendResponseProvider*) override
    {
        char st[40];
        probe::StatusText(ctx, st, sizeof(st));
        probe::Line("RQ_SEND_RESPONSE", ctx, st);
        return RQ_NOTIFICATION_CONTINUE;
    }
    REQUEST_NOTIFICATION_STATUS OnLogRequest(IHttpContext* ctx, IHttpEventProvider*) override
    {
        char st[40];
        probe::StatusText(ctx, st, sizeof(st));
        probe::Line("RQ_LOG_REQUEST", ctx, st);
        return RQ_NOTIFICATION_CONTINUE;
    }
    REQUEST_NOTIFICATION_STATUS OnEndRequest(IHttpContext* ctx, IHttpEventProvider*) override
    {
        char st[40];
        probe::StatusText(ctx, st, sizeof(st));
        probe::Line("RQ_END_REQUEST", ctx, st);
        return RQ_NOTIFICATION_CONTINUE;
    }
};

class CaptureGlobalModule : public CGlobalModule
{
public:
    GLOBAL_NOTIFICATION_STATUS OnGlobalPreBeginRequest(IPreBeginRequestProvider* provider) override
    {
        probe::Line("GL_PRE_BEGIN_REQUEST", provider->GetHttpContext(), "");
        return GL_NOTIFICATION_CONTINUE;
    }
    void Terminate() override { delete this; }
};
#endif

class CaptureFactory : public IHttpModuleFactory
{
public:
    HRESULT GetHttpModule(CHttpModule** module, IModuleAllocator*) override
    {
        *module = new (std::nothrow) CaptureModule();
        return *module ? S_OK : E_OUTOFMEMORY;
    }
    void Terminate() override { delete this; }
};
}

extern "C" __declspec(dllexport) HRESULT __stdcall RegisterModule(
    DWORD, IHttpModuleRegistrationInfo* info, IHttpServer* server)
{
    g_server = server;
    const DWORD notifications =
#ifdef CAPTURE_PROBE
        RQ_BEGIN_REQUEST | RQ_SEND_RESPONSE | RQ_LOG_REQUEST | RQ_END_REQUEST;
#else
        RQ_BEGIN_REQUEST | RQ_LOG_REQUEST;
#endif
    HRESULT hr = info->SetRequestNotifications(new (std::nothrow) CaptureFactory(), notifications, 0);
    if (FAILED(hr)) return hr;
    hr = info->SetPriorityForRequestNotification(RQ_BEGIN_REQUEST, PRIORITY_ALIAS_FIRST);
    if (FAILED(hr)) return hr;
#ifdef CAPTURE_PROBE
    hr = info->SetGlobalNotifications(new (std::nothrow) CaptureGlobalModule(), GL_PRE_BEGIN_REQUEST);
#endif
    return hr;
}
