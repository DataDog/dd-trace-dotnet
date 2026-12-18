// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "WalkExport.h"

#include <iostream>
#include <stdexcept>

namespace {
using namespace ReferenceChainBenchmark;

// Only the read-only traversal API used at dump end. No CLR or heap access.
struct FakeWalk
{
    enum class TraversalStopReason
    {
        None,
        FaultBudgetExhausted,
        UnexpectedException,
        FaultGuardUnavailable,
        VisitedMemoryBudgetExhausted,
        Unknown
    };

    TraversalStopReason stop = TraversalStopReason::None;
    bool trusted = true;
    uint32_t faults = 0;

    TraversalStopReason GetStopReason() const
    {
        return stop;
    }
    bool IsGCDescTrusted() const
    {
        return trusted;
    }
    uint32_t GetFaultCount() const
    {
        return faults;
    }
};

using Stop = FakeWalk::TraversalStopReason;
using Gate = WalkExport<FakeWalk>;
const WalkLosses NoLoss{0, 0, 0, 0, 0, 0, 0, 0};
const Gate::Files Tree{{"reference_tree.bin", {1, 0, 2}}, {"reference_tree.json", {'{', '}'}}};

void Check(bool condition, const char* message)
{
    if (!condition)
    {
        throw std::runtime_error(message);
    }
}

void CheckCut(FakeWalk walk, WalkLosses losses, Completion expected)
{
    Gate gate("rc-c1-synthetic-cut");
    auto decision = gate.Capture(1, walk, losses);
    Check(decision && decision->Status() == expected, "cut classification");
    walk = {};
    losses = {};
    auto held = gate.Take(1, 1, true, Tree);
    Check(held.paired && held.decision && held.decision->Status() == expected, "lost decision at reset");
    Check(held.v1.empty() && held.validationOnly == Tree && held.label == "rc-c1-synthetic-cut", "leaked cut");
    Check(gate.Suppressed() == 1, "count one suppressed tree, not two formats");
    gate.Capture(2, walk, NoLoss);
    auto clean = gate.Take(2, 2, true, Tree);
    Check(clean.v1 == Tree && clean.validationOnly.empty() && gate.Suppressed() == 1, "next dump recovery");
}

void CheckReasons()
{
    for (auto field : {&WalkLosses::depthLoss, &WalkLosses::partialReads, &WalkLosses::classLookupFailed,
                       &WalkLosses::sizeLookupFailed, &WalkLosses::bitmapCapHits, &WalkLosses::budgetCuts})
    {
        auto losses = NoLoss;
        losses.*field = 1;
        CheckCut({}, losses, Completion::Partial);
    }
    CheckCut({Stop::None, true, 1}, NoLoss, Completion::Partial);
    CheckCut({Stop::FaultBudgetExhausted, true, 16}, NoLoss, Completion::Partial);
    CheckCut({Stop::VisitedMemoryBudgetExhausted}, NoLoss, Completion::Partial);
    CheckCut({Stop::None, false}, NoLoss, Completion::Failed);
    CheckCut({Stop::UnexpectedException}, NoLoss, Completion::Failed);
    CheckCut({Stop::FaultGuardUnavailable}, NoLoss, Completion::Failed);
    CheckCut({Stop::Unknown}, NoLoss, Completion::Failed);
    CheckCut({}, {}, Completion::Failed);

    Gate gate("rc-c1-synthetic-combined");
    auto losses = NoLoss;
    losses.depthLoss = 2;
    losses.partialReads = 3;
    gate.Capture(1, {Stop::VisitedMemoryBudgetExhausted, true, 1}, losses);
    auto held = gate.Take(1, 1, true, Tree);
    Check(held.decision && held.decision->losses.depthLoss == 2u &&
              held.decision->losses.partialReads == 3u && held.decision->faults == 1u &&
              held.decision->stopReason == Stop::VisitedMemoryBudgetExhausted,
          "terminal reason hid earlier losses");
}

void CheckMissingEvidence()
{
    for (auto field : {&WalkLosses::depthLoss, &WalkLosses::partialReads, &WalkLosses::classLookupFailed,
                       &WalkLosses::sizeLookupFailed, &WalkLosses::bitmapCapHits, &WalkLosses::budgetCuts,
                       &WalkLosses::eligiblePinned, &WalkLosses::excludedWeak})
    {
        auto losses = NoLoss;
        losses.*field = std::nullopt;
        CheckCut({}, losses, Completion::Failed);
    }

    Gate gate("rc-c1-synthetic-incomplete");
    auto losses = NoLoss;
    losses.depthLoss = 7;
    losses.partialReads.reset();
    gate.Capture(1, {}, losses);
    auto held = gate.Take(1, 1, true, Tree);
    Check(held.decision && held.decision->Status() == Completion::Failed &&
              held.decision->losses.depthLoss == 7u && !held.decision->losses.partialReads &&
              held.decision->losses.budgetCuts == 0u && held.v1.empty() && held.validationOnly == Tree,
          "missing partial reads hid observed depth cuts or fabricated evidence");
}

void CheckSkipped()
{
    for (auto reason : {SkipReason::FaultGuardUnavailable, SkipReason::TraversalDisabled})
    {
        Gate gate("rc-c1-synthetic-skipped");
        gate.Capture(1, {}, NoLoss);
        auto skipped = gate.CaptureSkipped(2, reason);
        Check(skipped && skipped->dumpId == 2 && skipped->skipReason == reason &&
                  skipped->Status() == Completion::Failed && !skipped->stopReason && !skipped->faults &&
                  !skipped->layoutTrusted,
              "missing traverser reported a walk");
        auto held = gate.Take(2, 2, true, Tree);
        Check(held.decision && held.decision->dumpId == 2 && held.decision->skipReason == reason &&
                  held.v1.empty() && held.validationOnly == Tree,
              "skip retained previous decision");
        Check(!gate.Capture(2, {}, NoLoss), "skip did not advance watermark");
        gate.Capture(3, {}, NoLoss);
        gate.CaptureSkipped(4, reason);
        auto stale = gate.Take(3, 3, true, Tree);
        Check(!stale.decision && stale.v1.empty() && stale.mismatchedDecisionDumpId == 4u,
              "skip allowed previous tree");
    }
}

void CheckBudget(uint64_t limit, bool binding)
{
    Gate gate(binding ? "rc-c1-synthetic-binding" : "rc-c1-synthetic-nonbinding");
    auto losses = NoLoss;
    losses.eligiblePinned = 8;
    losses.excludedWeak = 3;
    if (limit < *losses.eligiblePinned)
    {
        losses.budgetCuts = *losses.eligiblePinned - limit;
    }
    auto decision = gate.Capture(1, {}, losses);
    Check(decision && decision->losses.eligiblePinned == 8u &&
              decision->losses.excludedWeak == 3u && decision->losses.budgetCuts == (binding ? 2u : 0u),
          "confused eligible, excluded and truncated roots");
    Check(decision->faults == 0u && decision->stopReason == Stop::None, "charged cuts as faults");
    Check(gate.Take(1, 1, true, Tree).v1.empty() == binding, "budget routing");
}

void CheckPairing()
{
    Gate gate("rc-c1-synthetic-pair");
    Check(!gate.Capture(0, {}, NoLoss), "invalid identity");
    Check(!gate.Take(0, 0, true, Tree).paired, "orphan export");
    gate.Capture(1, {}, NoLoss);
    Check(gate.Take(1, 1, true, Tree).v1 == Tree, "control bytes changed");
    Check(gate.Take(1, 1, true, {}).v1.empty() && gate.Suppressed() == 1, "empty retry counted");
    Check(gate.Take(1, 1, true, Tree).v1.empty(), "replayed export");
    Check(!gate.Capture(1, {}, NoLoss), "rearmed duplicate dump");
    gate.Capture(2, {}, NoLoss);
    Check(!gate.Take(2, 1, true, Tree).paired, "split histogram");
    Check(!gate.Take(2, 2, true, Tree).paired, "reused rejected pair");
    gate.Capture(3, {}, NoLoss);
    gate.Capture(4, {}, NoLoss);
    auto stale = gate.Take(3, 3, true, Tree);
    Check(!stale.paired && !stale.decision && stale.mismatchedDecisionDumpId == 4u &&
              stale.treeDumpId == 3 && stale.histogramDumpId == 3 && stale.v1.empty() && stale.validationOnly == Tree,
          "stale decision");
    Check(!gate.Take(4, 4, true, Tree).decision, "mismatched decision not consumed");
    gate.Capture(5, {}, NoLoss);
    Check(gate.Take(5, 5, false, Tree).v1.empty(), "invalid sequence");
    gate.Capture(6, {}, NoLoss);
    Check(!gate.Take(6, 6, true, {{"reference_tree.bin", {}}}).paired, "empty payload");
    Check(!gate.Capture(2, {}, NoLoss), "regressing dump");
    for (auto label : {"", "rc-c1-", "rc-c1-../bad", "rc-m5-control"})
    {
        Gate invalid(label);
        invalid.Capture(1, {}, NoLoss);
        Check(invalid.Take(1, 1, true, Tree).v1.empty(), "invalid label");
    }
}
} // namespace

int main()
{
    CheckReasons();
    CheckMissingEvidence();
    CheckSkipped();
    CheckBudget(10, false);
    CheckBudget(6, true);
    CheckPairing();
    std::cout << "Synthetic export checks passed. Decision: " << sizeof(Gate::Decision)
              << " bytes; gate including pending decision: " << sizeof(Gate) << " bytes.\n";
}
