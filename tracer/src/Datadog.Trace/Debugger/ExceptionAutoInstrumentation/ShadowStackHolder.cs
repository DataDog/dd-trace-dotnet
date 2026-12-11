// <copyright file="ShadowStackHolder.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Threading;

#nullable enable
namespace Datadog.Trace.Debugger.ExceptionAutoInstrumentation
{
    internal sealed class ShadowStackHolder
    {
        private static readonly AsyncLocal<ShadowStackTree?> ShadowStackTree = new();
        [ThreadStatic]
        private static ShadowStackTree? _lastShadowStackTreeOnThisThread;

        // Never an ended tree: a request's tree in the execution context resolves to the live tree held before it, if any, never to the thread's tree.
        public static ShadowStackTree? ShadowStack => IgnoringEndedOwnedTree(ShadowStackTree.Value) is { } tree ? tree.SkipEnded() : LiveTreeOnThisThread;

        // Reporting and tracking fall back to the thread's tree under the same rule: only while it hasn't ended.
        private static ShadowStackTree? LiveTreeOnThisThread => _lastShadowStackTreeOnThisThread is { IsEnded: false } tree ? tree : null;

        /// <summary>
        /// Gets the live tree to track the current execution context on, or null when there is none.
        /// For work running without the request's execution context, it creates a tree that ends with that request, and a new one for a later request.
        /// </summary>
        public static ShadowStackTree? GetShadowStackForTracking()
        {
            var contextTree = ShadowStackTree.Value;
            if (IgnoringEndedOwnedTree(contextTree) is { } current)
            {
                var live = current.SkipEnded();
                if (live is not null)
                {
                    _lastShadowStackTreeOnThisThread = live;
                }

                return live;
            }

            // The context can outlive the request, as a background loop's does: release the frames its ended tree kept.
            contextTree?.End();

            if (LiveTreeOnThisThread is not { } threadTree)
            {
                return null;
            }

            // The thread last ran a live request, but this execution context doesn't carry its tree.
            var tree = new ShadowStackTree(owner: threadTree.Owner ?? threadTree);
            ShadowStackTree.Value = tree;
            _lastShadowStackTreeOnThisThread = tree;
            return tree;
        }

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

        // A tree made for work without the request's execution context counts only until its request ends; after that the context is treated as having none.
        private static ShadowStackTree? IgnoringEndedOwnedTree(ShadowStackTree? contextTree) => contextTree is { Owner: not null, IsEnded: true } ? null : contextTree;
    }
}
