#pragma once
#include <httpserv.h>
#include <string>
namespace capture
{
// "classic", "integrated" or "unknown" for the worker process's application pool (cached).
std::string PipelineMode(IHttpServer* server);
}
