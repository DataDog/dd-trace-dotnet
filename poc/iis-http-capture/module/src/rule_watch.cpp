#include "rule_watch.h"
#include "eventlog.h"
#include <windows.h>
#include <atomic>
#include <mutex>
#include <string>

namespace capture
{
namespace
{
const wchar_t kRulePath[] = L"C:\\ProgramData\\Datadog\\HttpCapture\\rule.json";

struct State
{
    std::mutex lock;                       // guards everything below; never held across file I/O or parsing
    std::shared_ptr<const Rule> rule;
    int64_t loadedMtime = -1;              // -1: never loaded, 0: file missing
    ULONGLONG lastCheck = 0;
    std::string loadedRuleId;
};
State& S() { static State* s = new State(); return *s; }   // never destroyed: requests may still run during unload
std::atomic<size_t> g_records{0};

int64_t FileMtimeMs(bool* exists)
{
    WIN32_FILE_ATTRIBUTE_DATA d;
    if (!GetFileAttributesExW(kRulePath, GetFileExInfoStandard, &d)) { *exists = false; return 0; }
    *exists = true;
    ULARGE_INTEGER u;
    u.LowPart = d.ftLastWriteTime.dwLowDateTime;
    u.HighPart = d.ftLastWriteTime.dwHighDateTime;
    return static_cast<int64_t>(u.QuadPart / 10000); // 100 ns ticks to ms (since 1601, only compared)
}

// Reads and parses the file; no lock held.
std::shared_ptr<const Rule> LoadRule(bool exists)
{
    if (!exists) return nullptr;
    std::string text;
    HANDLE f = CreateFileW(kRulePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return nullptr;
    char buf[4096];
    DWORD got = 0;
    while (text.size() < 65536 && ReadFile(f, buf, sizeof(buf), &got, nullptr) && got > 0) text.append(buf, got);
    CloseHandle(f);
    std::string err;
    auto parsed = ParseRule(text, &err);
    if (!parsed)
    {
        ReportErrorOnce("rule_invalid", "DatadogHttpCapture: the rule file is invalid; capture is off.");
        return nullptr;
    }
    return std::make_shared<const Rule>(std::move(*parsed));
}
}

int64_t NowMs()
{
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER u;
    u.LowPart = ft.dwLowDateTime;
    u.HighPart = ft.dwHighDateTime;
    return static_cast<int64_t>(u.QuadPart / 10000) - 11644473600000LL;
}

std::shared_ptr<const Rule> CurrentRule()
{
    State& s = S();
    bool check;
    int64_t loaded;
    {
        std::lock_guard<std::mutex> guard(s.lock);
        ULONGLONG now = GetTickCount64();
        check = s.loadedMtime == -1 || ShouldCheckRuleFile(static_cast<int64_t>(now), static_cast<int64_t>(s.lastCheck));
        if (check) s.lastCheck = now;      // only one caller per interval does the work
        loaded = s.loadedMtime;
    }
    if (check)
    {
        bool exists = false;
        int64_t key = FileMtimeMs(&exists);
        if (!exists) key = 0;
        if (loaded == -1 || ShouldReloadRule(key, loaded))
        {
            std::shared_ptr<const Rule> next = LoadRule(exists);   // I/O and parsing outside the lock
            std::lock_guard<std::mutex> guard(s.lock);
            if (next && next->rule_id != s.loadedRuleId) { s.loadedRuleId = next->rule_id; g_records = 0; }
            s.rule = std::move(next);
            s.loadedMtime = key;
        }
    }
    std::shared_ptr<const Rule> r;
    {
        std::lock_guard<std::mutex> guard(s.lock);
        r = s.rule;
    }
    if (r && !RuleActive(*r, NowMs())) return nullptr;
    return r;
}

bool TryCountRecord(const Rule& rule)
{
    size_t n = g_records.fetch_add(1);
    return n < rule.max_records;
}
}
