// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "cor.h"
#include "corprof.h"

#include <string>

// Owns its text. No CLR metadata, debug-store views or cache entries are borrowed.
struct ManagedFrameText
{
    std::string ModuleName;
    std::string Frame;
    // Only a noncollectible definition can be used for deferred PDB lookup.
    ModuleID DebugModule = 0;
    mdMethodDef DebugMethod = mdMethodDefNil;
};
