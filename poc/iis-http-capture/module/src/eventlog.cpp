#include "eventlog.h"
#include <windows.h>
#include <mutex>
#include <set>
#include <string>

namespace capture
{
void ReportErrorOnce(const char* errorType, const char* message)
{
    try
    {
        static std::mutex lock;
        static std::set<std::string> seen;
        bool first;
        {
            std::lock_guard<std::mutex> guard(lock);
            first = seen.insert(errorType).second;
        }
        if (!first) return;
        HANDLE h = RegisterEventSourceW(nullptr, L"DatadogHttpCapture");
        if (h == nullptr) return;
        wchar_t wide[512];
        int n = MultiByteToWideChar(CP_UTF8, 0, message, -1, wide, 512);
        if (n > 0)
        {
            LPCWSTR strings[1] = {wide};
            ReportEventW(h, EVENTLOG_ERROR_TYPE, 0, 1, nullptr, 1, 0, strings, nullptr);
        }
        DeregisterEventSource(h);
    }
    catch (...)
    {
    }
}
}
