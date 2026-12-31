#pragma once
#include <string>

namespace capture
{
// The worker process cannot read applicationHost.config, and its own configuration view has no
// application pool list, so install-module.ps1 writes "<pool>=<classic|integrated>" lines to
// pipeline-modes.txt. Returns the pool's mode, or "unknown" when the pool has no valid line.
std::string PipelineModeFromMap(const std::string& map_text, const std::string& pool);
}
