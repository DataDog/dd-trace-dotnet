#pragma once
#include "core/rule.h"
#include <cstdint>
#include <memory>

namespace capture
{
// Current rule or null (capture off). Rechecks the rule file's modification time at most every
// 2 seconds; a missing file, invalid JSON or enabled=false means off.
std::shared_ptr<const Rule> CurrentRule();
int64_t NowMs(); // UTC milliseconds since the Unix epoch
// Counts a record against the rule's max_records (per process); false once the limit is reached.
bool TryCountRecord(const Rule& rule);
}
