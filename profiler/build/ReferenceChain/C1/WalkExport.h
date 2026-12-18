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
    uint64_t depthLoss;
    uint64_t partialReads;
    uint64_t classLookupFailed;
    uint64_t sizeLookupFailed;
    uint64_t bitmapCapHits;
    uint64_t budgetCuts;
    uint64_t eligiblePinned;
    uint64_t excludedWeak;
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
    StopReason stopReason;
    bool layoutTrusted;
    uint32_t faults;
    std::optional<WalkLosses> losses;

    Completion Status() const
    {
        if (dumpId == 0 || !losses || !layoutTrusted)
        {
            return Completion::Failed;
        }

        switch (stopReason)
        {
            case StopReason::None:
                if (faults || losses->depthLoss || losses->partialReads || losses->classLookupFailed ||
                    losses->sizeLookupFailed || losses->bitmapCapHits || losses->budgetCuts)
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

    // Call before resetting the traverser. A duplicate or regressing dump
    // cannot re-arm an export, even after the previous tree was consumed.
    std::optional<Decision> Capture(uint64_t dumpId, const Traverser& walk, std::optional<WalkLosses> losses)
    {
        _pending.reset();
        if (dumpId <= _lastDumpId)
        {
            return std::nullopt;
        }

        _lastDumpId = dumpId;
        _pending = Decision{dumpId, walk.GetStopReason(), walk.IsGCDescTrusted(), walk.GetFaultCount(), losses};
        return _pending;
    }

    // Use the existing diagnostic pair, not a second sequence counter.
    // Consume even invalid pairs so a later read cannot replay the decision.
    Result Take(uint64_t treeDumpId, uint64_t histogramDumpId, bool paired, Files files)
    {
        auto decision = std::exchange(_pending, std::nullopt);
        paired = paired && decision && decision->dumpId == treeDumpId && histogramDumpId == treeDumpId &&
                 !files.empty() && std::all_of(files.begin(), files.end(), [](const auto& file) {
                     return !file.first.empty() && !file.second.empty();
                 });
        Result result{_label, treeDumpId, histogramDumpId, decision, paired, {}, {}};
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
