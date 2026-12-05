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
            _scopeManager.Close(this);

            if (_finishOnClose)
            {
                Span.Finish();
            }

            if (wasActive
                && Span.ActivityBackingStore is { } backingStore
                && ReferenceEquals(ActivityBackedFactory.GetCurrentActivity(), backingStore.ActivityObject))
            {
                ActivityBackedFactory.SetCurrentActivity(_previousActivity);
            }
        }

        internal void OnActivated()
        {
            if (Span.ActivityBackingStore is { } backingStore)
            {
                _previousActivity = ActivityBackedFactory.GetCurrentActivity();
                if (!ReferenceEquals(_previousActivity, backingStore.ActivityObject))
                {
                    backingStore.PreviousActivity = _previousActivity;
                    ActivityBackedFactory.SetCurrentActivity(backingStore.ActivityObject);
                }
            }
        }

        internal void SetFinishOnClose(bool finishOnClose)
        {
            _finishOnClose = finishOnClose;
        }
    }
}
