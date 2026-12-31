#pragma once
#include <string>
namespace capture
{
// Appends one record line to captures-<pid>.jsonl (one WriteFile per line, under a lock).
// Returns false when the line was dropped (open failure, 100 MiB per-file cap, or write error).
bool WriteLine(const std::string& line);
}
