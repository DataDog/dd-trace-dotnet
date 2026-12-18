// <copyright file="ShadowStackTree.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Datadog.Trace.Debugger.Instrumentation.Collections;
using Datadog.Trace.Logging;
using Datadog.Trace.Vendors.Serilog.Events;

#nullable enable
namespace Datadog.Trace.Debugger.ExceptionAutoInstrumentation
{
    internal sealed class ShadowStackTree
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ShadowStackTree));

        // Shared by every tree, so an execution context uses one AsyncLocal slot however many requests left a frame active in it.
        private static readonly AsyncLocal<ActiveFrame?> ActiveFrames = new();

        private readonly HashSet<int> _uniqueSequencesLeaves = new();
        private readonly ConcurrentDictionary<TrackedStackFrameNode, Exception> _prematurelyUnwoundedFrames = new();
        private TrackedStackFrameNode? _trackedStackFrameRootNode;
        private volatile bool _isEnded;

        internal ShadowStackTree(ShadowStackTree? outer = null, ShadowStackTree? owner = null)
        {
            Outer = outer;
            Owner = owner;
        }

        public TrackedStackFrameNode? CurrentStackFrameNode
        {
            get
            {
                for (var frame = ActiveFrames.Value; frame is not null; frame = frame.Next)
                {
                    if (frame.Tree == this)
                    {
                        return frame.Node;
                    }
                }

                return null;
            }
        }

        // The live tree the execution context held when this one began, tracked again once this one ends.
        public ShadowStackTree? Outer { get; private set; }

        // For work running without the request's execution context: the request tree this one ends with.
        public ShadowStackTree? Owner { get; }

        // Work that outlives the request can still reach the tree, so it must check this.
        public bool IsEnded => _isEnded || Owner?._isEnded == true;

        public TrackedStackFrameNode Enter(MethodBase method, bool isInvalidPath = false)
        {
            var node = new TrackedStackFrameNode(CurrentStackFrameNode, method, isInvalidPath);
            SetCurrentStackFrameNode(node);
            return node;
        }

        public TrackedStackFrameNode EnterFake(MethodBase method)
        {
            var node = new FakeTrackedStackFrameNode(CurrentStackFrameNode, method);
            SetCurrentStackFrameNode(node);
            return node;
        }

        public bool Leave(TrackedStackFrameNode trackedStackFrameNode, Exception? exception)
        {
            var currentActiveNode = CurrentStackFrameNode;

            // If the top of the shadow stack is different from the unwinding frame, we consider it to be 'prematurely unwounded' and keep it for future unwindings.
            if (trackedStackFrameNode != currentActiveNode)
            {
                if (Log.IsEnabled(LogEventLevel.Debug))
                {
                    Log.Debug("Leave: The top of the shadowstack is different than the unwinding method, keeping it aside for future unwindings");
                }

                if (exception != null)
                {
                    _prematurelyUnwoundedFrames.TryAdd(trackedStackFrameNode, exception);
                }
                else
                {
                    Log.Debug("Leave: exception object is null.");
                }

                return false;
            }

            var parent = currentActiveNode!.RecordFunctionExit(exception);

            if (parent == null && exception != null)
            {
                _trackedStackFrameRootNode = currentActiveNode;
            }

            SetCurrentStackFrameNode(parent);

            // Try to handle previously collected prematurely unwounded frames.
            if (!_prematurelyUnwoundedFrames.IsEmpty &&
                parent is not null &&
                _prematurelyUnwoundedFrames.TryRemove(parent, out var prematureException))
            {
                Leave(parent, prematureException);
            }

            return _trackedStackFrameRootNode == currentActiveNode;
        }

        public void Leave(TrackedStackFrameNode trackedStackFrameNode)
        {
            Leave(trackedStackFrameNode, exception: null);
        }

        public ExceptionStackTreeRecord CreateResultReport(Exception exceptionPath, int stackSize = int.MaxValue)
        {
            var tree = new ExceptionStackTreeRecord();

            var rootNode = _trackedStackFrameRootNode ?? CurrentStackFrameNode;

            if (rootNode == null)
            {
                Log.Warning($"{nameof(ShadowStackTree)}: returning an empty tree.");
                return tree;
            }

            if (!rootNode.HasChildException(exceptionPath))
            {
                Log.Warning("The root node has a different exception. Root Node Exception: {RootNodeException}, Reported Exception: {ReportedException}", rootNode.LeavingException?.ToString(), exceptionPath?.ToString());
                return tree;
            }

            var knownNodes = new Stack<Tuple<int, TrackedStackFrameNode>>();
            knownNodes.Push(new Tuple<int, TrackedStackFrameNode>(0, rootNode));

            while (knownNodes.Count > 0 && tree.Frames.Count < stackSize)
            {
                var node = knownNodes.Pop();
                var level = node.Item1;
                var trackedStackFrame = node.Item2;

                if (trackedStackFrame.IsDisposed)
                {
                    throw new InvalidOperationException("Attempting to generate result report from a TrackedStackFrameNode which has already been disposed.");
                }

                if (trackedStackFrame.CapturingStrategy != SnapshotCapturingStrategy.None)
                {
                    tree.Add(level, trackedStackFrame);
                }

                if (trackedStackFrame.ChildNodes == null || !trackedStackFrame.ChildNodes.Any())
                {
                    break;
                }

                // TODO multiple children in AggregateException?
                knownNodes.Push(new Tuple<int, TrackedStackFrameNode>(level + 1, trackedStackFrame.ChildNodes.First()));
            }

            return tree;
        }

        public bool ContainsReport(Exception exceptionPath)
        {
            var rootNode = _trackedStackFrameRootNode ?? CurrentStackFrameNode;

            return rootNode?.HasChildException(exceptionPath) == true;
        }

        public bool AddUniqueId(int id)
        {
            lock (_uniqueSequencesLeaves)
            {
                return _uniqueSequencesLeaves.Add(id);
            }
        }

        // This tree, or the nearest outer tree, that hasn't ended.
        public ShadowStackTree? SkipEnded()
        {
            var tree = this;
            while (tree is { IsEnded: true })
            {
                tree = tree.Outer;
            }

            return tree;
        }

        // Frames aren't disposed: work the request left running may still be leaving them.
        public void End()
        {
            // Tracking calls this on every hit in a context whose owned tree has ended.
            if (_isEnded)
            {
                return;
            }

            _isEnded = true;
            _trackedStackFrameRootNode = null;
            _prematurelyUnwoundedFrames.Clear();

            // Skip outer trees that already ended, so overlapping requests don't build a chain that keeps them all alive.
            Outer = Outer?.SkipEnded();
        }

        // Replaces this tree's entry, and drops the entries of trees that ended.
        private void SetCurrentStackFrameNode(TrackedStackFrameNode? node)
        {
            ActiveFrame? others = null;
            for (var frame = ActiveFrames.Value; frame is not null; frame = frame.Next)
            {
                if (frame.Tree != this && !frame.Tree.IsEnded)
                {
                    others = new ActiveFrame(frame.Tree, frame.Node, others);
                }
            }

            ActiveFrames.Value = node is null || IsEnded ? others : new ActiveFrame(this, node, others);
        }

        // One tree's active frame in an execution context; Next holds the other trees' frames.
        private sealed class ActiveFrame
        {
            public ActiveFrame(ShadowStackTree tree, TrackedStackFrameNode node, ActiveFrame? next)
            {
                Tree = tree;
                Node = node;
                Next = next;
            }

            public ShadowStackTree Tree { get; }

            public TrackedStackFrameNode Node { get; }

            public ActiveFrame? Next { get; }
        }
    }
}
