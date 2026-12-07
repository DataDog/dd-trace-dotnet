// <copyright file="Scope.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Activity;
using Datadog.Trace.Logging;

namespace Datadog.Trace
{
    /// <summary>
    /// A scope is a handle used to manage the concept of an active span.
    /// Meaning that at a given time at most one span is considered active and
    /// all newly created spans that are not created with the ignoreActiveSpan
    /// parameter will be automatically children of the active span.
    /// </summary>
    internal sealed partial class Scope : IScope
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<Scope>();
        private readonly IScopeManager _scopeManager;
        private bool _finishOnClose;
        private object? _previousActivity;

        internal Scope(Scope? parent, Span span, IScopeManager scopeManager, bool finishOnClose)
        {
            Parent = parent;
            Span = span;
            _scopeManager = scopeManager;
            _finishOnClose = finishOnClose;
        }

        /// <summary>
        /// Gets the active span wrapped in this scope
        /// </summary>
        internal Span Span { get; }

        internal Scope? Parent { get; }

        internal Scope Root => Parent?.Root ?? this;

        public override string ToString()
            => StringUtil.Invariant($"Scope(TraceId={Span.TraceId128}, SpanId={Span.SpanId})");

        /// <summary>
        /// Closes the current scope and makes its parent scope active
        /// </summary>
        public void Dispose()
        {
            try
            {
                Close();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception thrown while disposing scope");
            }
        }

        /// <summary>
        /// Closes the current scope and makes its parent scope active
        /// </summary>
        internal void Close()
        {
            var wasActive = ReferenceEquals(_scopeManager.Active, this);
            var backingStore = wasActive && Span.ActivityBackingStore is { OwnsActivity: true } ownedStore
                ? ownedStore
                : null;
            var ownedActivity = backingStore?.ActivityObject;
            var wasOwnedCurrent = ownedActivity is not null
                                  && ReferenceEquals(ActivityBackedFactory.GetCurrentActivity(), ownedActivity);
            var resolvedRestore = backingStore is not null
                ? ResolveRestoreActivity(_finishOnClose ? ownedActivity : null)
                : null;

            if (backingStore is not null
                && ownedActivity is not null
                && !wasOwnedCurrent
                && !_finishOnClose
                && !Span.IsFinished
                && !ActivityBackedFactory.IsActivityStopped(ownedActivity))
            {
                ActivityBackedFactory.PushDetachedRestore(backingStore, resolvedRestore);
            }

            _scopeManager.Close(this);

            if (_finishOnClose)
            {
                if (backingStore is not null)
                {
                    Span.Finish(Span.Context.TraceContext.Clock.ElapsedSince(Span.StartTime), resolvedRestore, hasRestoreOverride: true);
                }
                else
                {
                    Span.Finish();
                }
            }

            if (wasOwnedCurrent)
            {
                var currentAfter = ActivityBackedFactory.GetCurrentActivity();
                if (ReferenceEquals(currentAfter, ownedActivity) || (_finishOnClose && currentAfter is null))
                {
                    var safeRestore = ActivityBackedFactory.FindRunningActivityOrNull(resolvedRestore);
                    if (!ReferenceEquals(currentAfter, safeRestore))
                    {
                        ActivityBackedFactory.SetCurrentActivity(safeRestore);
                    }
                }
            }
        }

        internal void OnActivated()
        {
            if (Span.ActivityBackingStore is { OwnsActivity: true } backingStore)
            {
                _previousActivity = ActivityBackedFactory.GetCurrentActivity();
                if (!ReferenceEquals(_previousActivity, backingStore.ActivityObject))
                {
                    ActivityBackedFactory.SetCurrentActivity(backingStore.ActivityObject);
                }
            }
        }

        internal object? ResolveRestoreActivity(object? excludingActivity = null)
        {
            var scope = this;
            var scopeDepth = 0;
            while (scope is not null && scopeDepth < ActivityBackedFactory.MaxParentWalkDepth)
            {
                var candidate = scope._previousActivity;
                if (candidate is null)
                {
                    return null;
                }

                // Walk any stopped (or about-to-stop) external Activity.Parent chain, checking at each
                // unusable node whether an ancestor Scope (possibly across intervening standard scopes)
                // owns it so we can continue restoring past Datadog-owned Activities whose Activity.Parent is null.
                var current = candidate;
                var activityDepth = 0;
                var jumpedToAncestor = false;
                while (current is not null && activityDepth < ActivityBackedFactory.MaxParentWalkDepth)
                {
                    if (!ReferenceEquals(current, excludingActivity)
                        && !ActivityBackedFactory.IsActivityStopped(current))
                    {
                        return current;
                    }

                    var ownerScope = FindAncestorOwningActivity(scope.Parent, current);
                    if (ownerScope is not null)
                    {
                        scope = ownerScope;
                        scopeDepth++;
                        jumpedToAncestor = true;
                        break;
                    }

                    current = ActivityBackedFactory.GetParentActivity(current);
                    activityDepth++;
                }

                if (!jumpedToAncestor)
                {
                    return null;
                }
            }

            return null;
        }

        private static Scope? FindAncestorOwningActivity(Scope? scope, object activity)
        {
            var depth = 0;
            while (scope is not null && depth < ActivityBackedFactory.MaxParentWalkDepth)
            {
                if (scope.Span.ActivityBackingStore is { OwnsActivity: true } ownedStore
                    && ReferenceEquals(ownedStore.ActivityObject, activity))
                {
                    return scope;
                }

                scope = scope.Parent;
                depth++;
            }

            return null;
        }

        internal void SetFinishOnClose(bool finishOnClose)
        {
            _finishOnClose = finishOnClose;
        }
    }
}
