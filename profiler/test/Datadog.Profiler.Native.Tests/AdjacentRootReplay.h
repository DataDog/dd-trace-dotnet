// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "ReferenceChainTraverser.h"
#include <array>

// rc-b1-adjacent: one instance per synthetic dump. Only the test executable's
// copy of the traverser observes this trial. The normal walk always writes to
// its real tree; running out of scratch never requires restarting a root.
class AdjacentRootReplay
{
public:
    static constexpr size_t Capacity = 256; // includes the root

    explicit AdjacentRootReplay(ReferenceChainTraverser& traverser) :
        _traverser(traverser)
    {
    }

    AdjacentRootReplay(const AdjacentRootReplay&) = delete;
    AdjacentRootReplay& operator=(const AdjacentRootReplay&) = delete;

    void Traverse(const RootInfo& root)
    {
        // Scope the observer outside the guard: fault recovery skips destructors.
        struct Scope
        {
            AdjacentRootReplay* previous;
            ~Scope()
            {
                Active = previous;
            }
        } scope{Active};
        Active = this;
        _traverser.TraverseFromSingleRoot(root);
        _nodes.fill(nullptr);
    }

    static AdjacentRootReplay* For(const ReferenceChainTraverser* traverser)
    {
        return Active != nullptr && &Active->_traverser == traverser ? Active : nullptr;
    }

    static void Reject(const ReferenceChainTraverser* traverser)
    {
        if (auto* replay = For(traverser))
        {
            replay->Discard();
        }
    }

    // Restrict the first trial to the simple direct layout used by the
    // fixtures. A malformed series may otherwise be silently skipped.
    static const GCDesc::GCDescSeries* GetSupportedLayout(ClassID type, SIZE_T size, ptrdiff_t seriesCount)
    {
        if (seriesCount != 1 || size > PTRDIFF_MAX)
        {
            return nullptr;
        }
        const auto* descriptors = reinterpret_cast<const ptrdiff_t*>(type) - 1;
        const auto& series = reinterpret_cast<const GCDesc::GCDescSeries*>(descriptors)[-1];
        if (series.offset < static_cast<ptrdiff_t>(sizeof(void*)) || series.offset % sizeof(void*) != 0 ||
            static_cast<SIZE_T>(series.offset) >= size || series.encodedSize > -series.offset)
        {
            return nullptr;
        }
        const ptrdiff_t bytes = series.encodedSize + static_cast<ptrdiff_t>(size);
        return bytes > 0 && bytes % sizeof(void*) == 0 ? &series : nullptr;
    }

    // SeedRoot has already counted this occurrence, including its own category
    // and first field, and marked it visited. Never copy a merged root node.
    bool Begin(const RootInfo& root, TypeTreeNode* node, uint64_t processed)
    {
        // Still inside the seed guard. Only a single series is supported;
        // copy its contents, never a pointer into mutable MethodTable storage.
        const auto* series = GetSupportedLayout(root.classID, root.layoutSize, GCDesc::GetSeriesCount(root.classID));
        if (series == nullptr)
        {
            Discard();
            return false;
        }
        _nodes[0] = node;
        if (_complete && processed == roots && root.address == _address &&
            root.classID == _classID && root.layoutSize == _layoutSize &&
            series->offset == _rootSeries.offset && series->encodedSize == _rootSeries.encodedSize)
        {
            for (size_t i = 1; i < _count; ++i)
            {
                const auto& entry = _scratch[i];
                auto* child = _nodes[entry.parent]->GetOrCreateChild(entry.type);
                child->instanceCount += entry.instances;
                _nodes[i] = child;
            }
            ++hits;
            return true;
        }

        _complete = false;
        _address = root.address;
        _classID = root.classID;
        _layoutSize = root.layoutSize;
        _rootSeries = *series;
        _count = 1;
        peakEntries = (std::max)(peakEntries, _count);
        return false;
    }

    // Pointers are temporary identities during a single walk, not cached
    // values. Record only this walk's increments in first-creation order.
    void Record(TypeTreeNode* parent, TypeTreeNode* child)
    {
        if (_count == 0)
        {
            return;
        }
        size_t parentIndex = _count;
        for (size_t i = 0; i < _count; ++i)
        {
            if (_nodes[i] == child)
            {
                ++_scratch[i].instances;
                return;
            }
            if (_nodes[i] == parent)
            {
                parentIndex = i;
            }
        }
        if (_count == Capacity || parentIndex == _count)
        {
            Discard();
            return;
        }
        _scratch[_count] = {parentIndex, child->typeID, 1};
        _nodes[_count++] = child;
        peakEntries = (std::max)(peakEntries, _count);
    }

    void Discard()
    {
        _complete = false;
        _count = 0;
    }

    void Finish(uint64_t processed, uint64_t traversed)
    {
        roots = processed;
        expansions = traversed;
        _complete = _count > 1;
    }

    uint64_t roots = 0;
    uint64_t expansions = 0;
    size_t hits = 0;
    size_t peakEntries = 0;

private:
    struct Entry
    {
        size_t parent;
        ClassID type;
        uint64_t instances;
    };

    inline static thread_local AdjacentRootReplay* Active = nullptr;
    ReferenceChainTraverser& _traverser;
    uintptr_t _address = 0;
    ClassID _classID = 0;
    SIZE_T _layoutSize = 0;
    GCDesc::GCDescSeries _rootSeries{};
    bool _complete = false;
    size_t _count = 0;
    std::array<Entry, Capacity> _scratch{};
    std::array<TypeTreeNode*, Capacity> _nodes{};
};
