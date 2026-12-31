#include "pipeline_mode.h"
#include "eventlog.h"
#include "core/pipeline_map.h"
#include <windows.h>
#include <mutex>

namespace capture
{
namespace
{
// Neither IHttpServer::GetAdminManager (empty applicationPools collection) nor applicationHost.config
// (not readable by the pool identity) works in the worker process on this machine, so install-module.ps1
// writes pipeline-modes.txt and the module reads it.
std::string ReadFileText(const wchar_t* path)
{
    std::string text;
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return text;
    char buf[16384];
    DWORD got = 0;
    while (text.size() < (8u << 20) && ReadFile(f, buf, sizeof(buf), &got, nullptr) && got > 0) text.append(buf, got);
    CloseHandle(f);
    return text;
}

std::string Query(IHttpServer* server)
{
    PCWSTR pool = server->GetAppPoolName();
    if (pool == nullptr) return "unknown";
    char poolUtf8[256];
    if (WideCharToMultiByte(CP_UTF8, 0, pool, -1, poolUtf8, sizeof(poolUtf8), nullptr, nullptr) <= 0) return "unknown";

    std::string text = ReadFileText(L"C:\\ProgramData\\Datadog\\HttpCapture\\pipeline-modes.txt");
    std::string mode = PipelineModeFromMap(text, poolUtf8);
    if (mode == "unknown")
        ReportErrorOnce("pipeline_mode", "DatadogHttpCapture: pipeline-modes.txt has no entry for this application pool; capture.pipeline is unknown.");
    return mode;
}
}

std::string PipelineMode(IHttpServer* server)
{
    static std::once_flag once;
    static std::string mode = "unknown";
    std::call_once(once, [&] { try { mode = Query(server); } catch (...) { mode = "unknown"; } });
    return mode;
}
}
