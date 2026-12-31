#include "pch.h"

#include "../../src/Datadog.Tracer.Native/debugger_probes_instrumentation_requester.h"
#include "../../src/Datadog.Tracer.Native/debugger_probes_tracker.h"

#include <cstdlib>

using namespace debugger;

namespace
{
// What Marshal.FreeHGlobal does on the managed side.
void FreeHGlobal(const WCHAR* value)
{
#ifdef _WIN32
    LocalFree(const_cast<WCHAR*>(value));
#else
    free(const_cast<WCHAR*>(value));
#endif
}
} // namespace

TEST(DebuggerProbeStatus, ErrorMessageSurvivesRewriteAndRemovalAfterTheCall)
{
    const shared::WSTRING probeId = WStr("debugger-probe-status-test");
    auto* tracker = ProbesMetadataTracker::Instance();
    tracker->CreateNewProbeIfNotExists(probeId);
    tracker->SetErrorProbeStatus(probeId, WStr("first error"));

    WCHAR* probeIds[] = {const_cast<WCHAR*>(probeId.c_str())};
    DebuggerProbeStatus status{};
    ASSERT_EQ(1, DebuggerProbesInstrumentationRequester::GetProbesStatuses(probeIds, 1, &status));

    // What another thread can do before managed code has copied the strings.
    tracker->SetErrorProbeStatus(probeId, WStr("other error"));
    tracker->RemoveProbes({probeId});

    EXPECT_EQ(WStr("first error"), shared::WSTRING(status.errorMessage));

    FreeHGlobal(status.probeId);
    FreeHGlobal(status.errorMessage);
}
