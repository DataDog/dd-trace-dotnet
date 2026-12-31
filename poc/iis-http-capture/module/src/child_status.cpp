#include "child_status.h"
#include <map>
#include <mutex>

namespace capture
{
namespace
{
using StatusMap = std::map<unsigned long long, std::pair<unsigned short, unsigned short>>;
std::mutex& Lock() { static std::mutex m; return m; }
StatusMap& Map() { static StatusMap* m = new StatusMap(); return *m; } // never destroyed: workers may log during unload
unsigned long long IdOf(IHttpContext* c) { return c->GetRequest()->GetRawHttpRequest()->RequestId; }
}

void RememberChildStatus(IHttpContext* child)
{
    USHORT st = 0, sub = 0;
    child->GetResponse()->GetStatus(&st, &sub);
    const unsigned long long id = IdOf(child);
    try
    {
        std::lock_guard<std::mutex> guard(Lock());
        StatusMap& map = Map();
        if (map.size() > 1000) map.clear(); // a root that never logs must not grow the map without bound
        map[id] = {st, sub};
    }
    catch (...)
    {
        // out of memory: the root keeps its own status; the lock is already released
    }
}

void ApplyChildStatus(IHttpContext* root, unsigned short* status, unsigned short* substatus)
{
    const unsigned long long id = IdOf(root);
    std::lock_guard<std::mutex> guard(Lock());
    StatusMap& map = Map();
    auto it = map.find(id);
    if (it != map.end())
    {
        *status = it->second.first;
        *substatus = it->second.second;
        map.erase(it);
    }
}
}
