// <copyright file="ShadowStackHolder.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Logging;

#nullable enable
namespace Datadog.Trace.Debugger.ExceptionAutoInstrumentation
{
    internal sealed class ShadowStackHolder
    {
        private static readonly IDatadogLogger Logger = DatadogLogging.GetLoggerFor<ShadowStackHolder>();
        private static readonly AsyncLocal<ShadowStackTree?> ShadowStackTree = new();
        [ThreadStatic]
        private static ShadowStackTree? _lastShadowStackTreeOnThisThread;

        public static ShadowStackTree? ShadowStack
        {
            // An ended tree in the execution context resolves to the live tree held before it, if any, never to the thread's tree.
            get => ShadowStackTree.Value is { } tree ? tree.SkipEnded() : _lastShadowStackTreeOnThisThread;
            set => ShadowStackTree.Value = value!;
        }

        public static bool IsShadowStackTrackingEnabled => ShadowStack is { IsEnded: false };

        /// <summary>
        /// Gets the live tree to track the current execution context on, or null when there is none.
        /// </summary>
        public static ShadowStackTree? GetShadowStackForTracking()
        {
            if (ShadowStackTree.Value is { } current)
            {
                var live = current.SkipEnded();
                if (live is not null)
                {
                    _lastShadowStackTreeOnThisThread = live;
                }

                return live;
            }

            if (_lastShadowStackTreeOnThisThread is not { IsEnded: false } threadTree)
            {
                return null;
            }

            // The thread last ran a live request, but this execution context doesn't carry its tree. Track this work on its own tree, which ends with that request.
            var tree = new ShadowStackTree(owner: threadTree.Owner ?? threadTree);
            ShadowStackTree.Value = tree;
            _lastShadowStackTreeOnThisThread = tree;
            return tree;
        }

        // The live tree the execution context held is kept, and tracked again when this one ends.
        public static ShadowStackTree BeginRequest()
        {
            var tree = new ShadowStackTree(outer: ShadowStackTree.Value?.SkipEnded());
            ShadowStackTree.Value = tree;
            _lastShadowStackTreeOnThisThread = tree;
            return tree;
        }

        public static void EndRequest(ShadowStackTree tree)
        {
            tree.End();

            // Execution contexts holding the tree now see it as ended; only this thread's tree needs switching back.
            var threadTree = _lastShadowStackTreeOnThisThread;
            if (ReferenceEquals(threadTree, tree) || ReferenceEquals(threadTree?.Owner, tree))
            {
                _lastShadowStackTreeOnThisThread = tree.SkipEnded();
            }
        }

        public static void DisableShadowStackTracking()
        {
            Logger.Information("DisableShadowStackTracking called on threadID {ManagedThreadId} and taskId {CurrentId}.", Environment.CurrentManagedThreadId, Task.CurrentId);
            ShadowStackTree.Value = null;
            _lastShadowStackTreeOnThisThread = null;
        }
    }
}
