// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include <algorithm>
#include <cstdint>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace ReferenceChainBenchmark {
// Copied at dump end, never inferred from the number of serialized nodes.
// Unknown counters must not be substituted with zero.
struct WalkLosses
{
    std::optional<uint64_t> depthLoss;
    std::optional<uint64_t> partialReads;
    std::optional<uint64_t> classLookupFailed;
    std::optional<uint64_t> sizeLookupFailed;
    std::optional<uint64_t> bitmapCapHits;
    std::optional<uint64_t> budgetCuts;
    std::optional<uint64_t> eligiblePinned;
    std::optional<uint64_t> excludedWeak;

    bool AllObserved() const
    {
        return depthLoss && partialReads && classLookupFailed && sizeLookupFailed && bitmapCapHits && budgetCuts &&
               eligiblePinned && excludedWeak;
    }
};

enum class SkipReason
{
    FaultGuardUnavailable,
    TraversalDisabled
};

enum class Completion
{
    Complete,
    Partial,
    Failed
};

// Keep the traverser's actual stop reason alongside non-terminal losses.
// A recovered fault is evidence of a gap, not necessarily budget exhaustion.
template <typename StopReason>
struct WalkDecision
{
    uint64_t dumpId;
    std::optional<StopReason> stopReason;
    std::optional<bool> layoutTrusted;
    std::optional<uint32_t> faults;
    WalkLosses losses;
    std::optional<SkipReason> skipReason;

    Completion Status() const
    {
        if (dumpId == 0 || skipReason || !stopReason || !layoutTrusted.value_or(false) || !faults ||
            !losses.AllObserved())
        {
            return Completion::Failed;
        }

        switch (*stopReason)
        {
            case StopReason::None:
                if (*faults || *losses.depthLoss || *losses.partialReads || *losses.classLookupFailed ||
                    *losses.sizeLookupFailed || *losses.bitmapCapHits || *losses.budgetCuts)
                {
                    return Completion::Partial;
                }
                return Completion::Complete;
            case StopReason::FaultBudgetExhausted:
            case StopReason::VisitedMemoryBudgetExhausted:
                return Completion::Partial;
            case StopReason::UnexpectedException:
            case StopReason::FaultGuardUnavailable:
            default:
                return Completion::Failed;
        }
    }
};

// Benchmark only. One instance per labeled process, serialized under the
// caller's histogram lock. Histogram output never depends on this policy.
template <typename Traverser>
class WalkExport
{
public:
    using Decision = WalkDecision<typename Traverser::TraversalStopReason>;
    using Files = std::vector<std::pair<std::string, std::vector<uint8_t>>>;

    struct Result
    {
        std::string label;
        uint64_t treeDumpId;
        uint64_t histogramDumpId;
        std::optional<Decision> decision;
        std::optional<uint64_t> mismatchedDecisionDumpId;
        bool paired;
        Files v1;
        Files validationOnly;
    };

    explicit WalkExport(std::string label) :
        _label(std::move(label))
    {
    }
    WalkExport(const WalkExport&) = delete;
    WalkExport& operator=(const WalkExport&) = delete;

    // Call before resetting the traverser.
    std::optional<Decision> Capture(uint64_t dumpId, const Traverser& walk, const WalkLosses& losses)
    {
        return Record({dumpId, walk.GetStopReason(), walk.IsGCDescTrusted(), walk.GetFaultCount(), losses, std::nullopt});
    }

    // A histogram can finish without a traverser. Do not invent a clean walk.
    std::optional<Decision> CaptureSkipped(uint64_t dumpId, SkipReason reason, const WalkLosses& losses = {})
    {
        return Record({dumpId, std::nullopt, std::nullopt, std::nullopt, losses, reason});
    }

    // Use the existing diagnostic pair, not a second sequence counter.
    // Consume even invalid pairs so a later read cannot replay the decision.
    Result Take(uint64_t treeDumpId, uint64_t histogramDumpId, bool paired, Files files)
    {
        auto decision = std::exchange(_pending, std::nullopt);
        std::optional<uint64_t> mismatch;
        if (decision && decision->dumpId != treeDumpId)
        {
            mismatch = decision->dumpId;
            decision.reset();
        }
        paired = paired && decision && histogramDumpId == treeDumpId &&
                 !files.empty() && std::all_of(files.begin(), files.end(), [](const auto& file) {
                     return !file.first.empty() && !file.second.empty();
                 });
        Result result{_label, treeDumpId, histogramDumpId, decision, mismatch, paired, {}, {}};
        if (paired && decision->Status() == Completion::Complete && HasTrialLabel())
        {
            result.v1 = std::move(files);
        }
        else if (!files.empty())
        {
            ++_suppressed;
            result.validationOnly = std::move(files);
        }
        return result;
    }

    uint64_t Suppressed() const
    {
        return _suppressed;
    }

private:
    // A duplicate or regressing dump cannot re-arm a consumed export.
    std::optional<Decision> Record(const Decision& decision)
    {
        _pending.reset();
        if (decision.dumpId <= _lastDumpId)
        {
            return std::nullopt;
        }

        _lastDumpId = decision.dumpId;
        _pending = decision;
        return _pending;
    }

    bool HasTrialLabel() const
    {
        return _label.size() > 6 && _label.compare(0, 6, "rc-c1-") == 0 &&
               _label.find_first_not_of("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-") ==
                   std::string::npos;
    }

    const std::string _label;
    uint64_t _lastDumpId = 0;
    uint64_t _suppressed = 0;
    std::optional<Decision> _pending;
};
} // namespace ReferenceChainBenchmark
