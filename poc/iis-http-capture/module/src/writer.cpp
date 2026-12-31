#include "writer.h"
#include "eventlog.h"
#include <windows.h>
#include <mutex>

namespace capture
{
namespace
{
const unsigned long long kMaxFileBytes = 100ull * 1024 * 1024;
std::mutex g_lock;
HANDLE g_file = INVALID_HANDLE_VALUE;
unsigned long long g_bytes = 0;
ULONGLONG g_nextOpenTry = 0;

// Called with g_lock held.
bool Open(const char** error)
{
    ULONGLONG now = GetTickCount64();
    if (now < g_nextOpenTry) return false;
    // The installer creates and secures out\; the module never creates or changes folders.
    wchar_t path[MAX_PATH];
    swprintf_s(path, L"C:\\ProgramData\\Datadog\\HttpCapture\\out\\captures-%lu.jsonl", GetCurrentProcessId());
    g_file = CreateFileW(path, FILE_APPEND_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_DELETE,
                         nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (g_file == INVALID_HANDLE_VALUE)
    {
        g_nextOpenTry = now + 5000; // do not retry on every request
        *error = "DatadogHttpCapture: cannot open the capture output file; records are dropped.";
        return false;
    }
    LARGE_INTEGER size{};
    GetFileSizeEx(g_file, &size);
    g_bytes = static_cast<unsigned long long>(size.QuadPart);
    return true;
}
}

bool WriteLine(const std::string& line)
{
    const char* error = nullptr;
    const char* errorType = "output";
    bool ok = false;
    {
        // One WriteFile per line under the lock; no allocation happens while it is held.
        std::lock_guard<std::mutex> guard(g_lock);
        if (g_file != INVALID_HANDLE_VALUE || Open(&error))
        {
            if (g_bytes + line.size() <= kMaxFileBytes)
            {
                DWORD written = 0;
                if (WriteFile(g_file, line.data(), static_cast<DWORD>(line.size()), &written, nullptr) && written == line.size())
                {
                    g_bytes += written;
                    ok = true;
                }
                else
                {
                    error = "DatadogHttpCapture: writing a capture record failed; the record is dropped.";
                }
            }
            else
            {
                errorType = "output_cap";
                error = "DatadogHttpCapture: the capture output file reached its size cap; the record is dropped.";
            }
        }
    }
    if (error != nullptr) ReportErrorOnce(errorType, error); // outside the lock
    return ok;
}
}
