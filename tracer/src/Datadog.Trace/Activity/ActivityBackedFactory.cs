// <copyright file="ActivityBackedFactory.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Tagging;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal static class ActivityBackedFactory
    {
        internal const int MaxParentWalkDepth = 64;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ActivityBackedFactory));
        private static readonly Lazy<ActivityRuntime?> Runtime = new(InitializeRuntime);
        private static readonly AsyncLocal<DetachedRestoreEntry?> DetachedRestoreStack = new();

        private delegate object? StartActivityDelegate(
            object source,
            string operationName,
            int activityKind,
            string? traceParent,
            string? traceState,
            bool isRemote,
            string? explicitRootTraceParent,
            DateTimeOffset startTime);

        private delegate void AddEventDelegate(
            object activity,
            string name,
            DateTimeOffset timestamp,
            IEnumerable<KeyValuePair<string, object>>? attributes);

        public static bool OnShouldListenTo<T>(T source)
            where T : ISource
            => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal);

        internal static object? GetCurrentActivity() => Runtime.Value?.GetCurrentActivity();

        internal static void SetCurrentActivity(object? activity) => Runtime.Value?.SetCurrentActivity(activity);

        internal static object? GetParentActivity(object activity)
            => Runtime.Value?.GetParentActivity(activity);

        internal static bool IsActivityInstance([NotNullWhen(true)] object? instance)
            => Runtime.Value is { } runtime && instance is not null && runtime.ActivityType.IsInstanceOfType(instance);

        internal static bool IsActivityStopped(object activity)
            => Runtime.Value is { } runtime && runtime.IsActivityStopped(activity);

        internal static bool HasEvents(IActivity5 activity)
            => HasEvents(activity.Events);

        internal static bool HasEvents([NotNullWhen(true)] IEnumerable? events)
        {
            if (events is null or Array { Length: 0 })
            {
                return false;
            }

            if (Runtime.Value is { EmptyEvents: { } emptyEvents } && ReferenceEquals(events, emptyEvents))
            {
                return false;
            }

            return true;
        }

        internal static void AddEvent(object activity, SpanEvent spanEvent)
        {
            var attributes = spanEvent.Attributes is { Count: > 0 } ? spanEvent.Attributes : null;
            Runtime.Value?.AddEvent(activity, spanEvent.Name, spanEvent.Timestamp, attributes);
        }

        internal static void PushDetachedRestore(ActivityBackingStore store, object? restoreActivity)
        {
            var head = PruneDetachedRestoreEntries(DetachedRestoreStack.Value, removeStore: store, depth: 0);
            DetachedRestoreStack.Value = new DetachedRestoreEntry(store, restoreActivity, head);
        }

        internal static object? TakeDetachedRestore(ActivityBackingStore store)
        {
            var current = DetachedRestoreStack.Value;
            if (current is null)
            {
                return null;
            }

            object? found = null;
            var matched = false;
            var updated = RemoveAndPruneDetachedRestoreEntries(current, store, depth: 0, ref matched, ref found);
            if (matched || !ReferenceEquals(updated, current))
            {
                DetachedRestoreStack.Value = updated;
            }

            return found;
        }

        internal static object? FindRunningActivityOrNull(object? activity)
        {
            if (activity is null)
            {
                return null;
            }

            var runtime = Runtime.Value;
            if (runtime is null)
            {
                return null;
            }

            var current = activity;
            var depth = 0;
            while (current is not null && depth < MaxParentWalkDepth)
            {
                if (!runtime.IsActivityStopped(current))
                {
                    return current;
                }

                current = runtime.GetParentActivity(current);
                depth++;
            }

            return null;
        }

        internal static bool TryStart(
            string operationName,
            ITags? tags,
            ISpanContext? parent,
            ISpanContext? activeParent,
            DateTimeOffset? startTime,
            TraceId explicitTraceId,
            ulong explicitSpanId,
            bool traceId128BitGenerationEnabled,
            [NotNullWhen(true)] out ActivityBackingStore? backingStore,
            out ISpanContext? resolvedParent,
            out TraceId traceId,
            out ulong spanId,
            [NotNullWhen(true)] out string? rawTraceId,
            [NotNullWhen(true)] out string? rawSpanId)
            => TryStartWithReservedStarter(
                Runtime.Value?.ReservedSpanIdStarter,
                operationName,
                tags,
                parent,
                activeParent,
                startTime,
                explicitTraceId,
                explicitSpanId,
                traceId128BitGenerationEnabled,
                out backingStore,
                out resolvedParent,
                out traceId,
                out spanId,
                out rawTraceId,
                out rawSpanId);

        [TestingAndPrivateOnly]
        internal static bool TryStartWithReservedStarter(
            ActivityBackedReservedSpanIdStarter? reservedSpanIdStarter,
            string operationName,
            ITags? tags,
            ISpanContext? parent,
            ISpanContext? activeParent,
            DateTimeOffset? startTime,
            TraceId explicitTraceId,
            ulong explicitSpanId,
            bool traceId128BitGenerationEnabled,
            [NotNullWhen(true)] out ActivityBackingStore? backingStore,
            out ISpanContext? resolvedParent,
            out TraceId traceId,
            out ulong spanId,
            [NotNullWhen(true)] out string? rawTraceId,
            [NotNullWhen(true)] out string? rawSpanId)
        {
            var runtime = Runtime.Value;
            if (runtime is null)
            {
                backingStore = null;
                resolvedParent = parent;
                traceId = default;
                spanId = 0;
                rawTraceId = null;
                rawSpanId = null;
                return false;
            }

            return TryStartCore(
                runtime,
                reservedSpanIdStarter,
                operationName,
                tags,
                parent,
                activeParent,
                startTime,
                explicitTraceId,
                explicitSpanId,
                traceId128BitGenerationEnabled,
                out backingStore,
                out resolvedParent,
                out traceId,
                out spanId,
                out rawTraceId,
                out rawSpanId);
        }

        internal static bool TryEmitParentContextSetup(
            ILGenerator il,
            Type activityContextType,
            LocalBuilder contextLocal,
            Label readyLabel,
            Label returnNullLabel)
        {
            var activityContextByRef = activityContextType.MakeByRefType();

            // DiagnosticSource 7+ provides TryParse(string?, string?, bool, out ActivityContext).
            // DiagnosticSource 6 provides TryParse(string?, string?, out ActivityContext) + 5-arg ctor for isRemote.
            var tryParse4 = activityContextType.GetMethod(
                "TryParse",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                [typeof(string), typeof(string), typeof(bool), activityContextByRef],
                modifiers: null);

            var tryParse3 = tryParse4 is null
                ? activityContextType.GetMethod(
                    "TryParse",
                    BindingFlags.Public | BindingFlags.Static,
                    binder: null,
                    [typeof(string), typeof(string), activityContextByRef],
                    modifiers: null)
                : null;

            ConstructorInfo? contextCtor5 = null;
            foreach (var ctor in activityContextType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                var parameters = ctor.GetParameters();
                if (parameters.Length == 5
                    && parameters[3].ParameterType == typeof(string)
                    && parameters[4].ParameterType == typeof(bool))
                {
                    contextCtor5 = ctor;
                    break;
                }
            }

            var getTraceId = activityContextType.GetProperty("TraceId", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            var getSpanId = activityContextType.GetProperty("SpanId", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            var getTraceFlags = activityContextType.GetProperty("TraceFlags", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            var getTraceState = activityContextType.GetProperty("TraceState", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;

            if ((tryParse4 is null && tryParse3 is null)
                || contextCtor5 is null
                || getTraceId is null)
            {
                return false;
            }

            var ctorParameters = contextCtor5.GetParameters();
            var spanIdType = ctorParameters[1].ParameterType;
            var traceFlagsType = ctorParameters[2].ParameterType;
            if (ctorParameters[0].ParameterType != getTraceId.ReturnType
                || !spanIdType.IsValueType
                || !traceFlagsType.IsEnum
                || Enum.GetUnderlyingType(traceFlagsType) != typeof(int))
            {
                return false;
            }

            if (tryParse4 is null && (tryParse3 is null || getSpanId is null || getTraceFlags is null || getTraceState is null))
            {
                return false;
            }

            var emptySpanIdLocal = il.DeclareLocal(spanIdType);
            var checkExplicitRootLabel = il.DefineLabel();

            // Initialize parentContext = default(ActivityContext)
            il.Emit(OpCodes.Ldloca_S, contextLocal);
            il.Emit(OpCodes.Initobj, activityContextType);

            // if (traceParent == null) goto checkExplicitRootLabel;
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, checkExplicitRootLabel);

            if (tryParse4 is not null)
            {
                // if (!ActivityContext.TryParse(traceParent, traceState, isRemote, out contextLocal)) return null;
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Ldarg_S, (byte)5);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse4, null);
                il.Emit(OpCodes.Brfalse, returnNullLabel);
                il.Emit(OpCodes.Br, readyLabel);
            }
            else if (tryParse3 is not null && getSpanId is not null && getTraceFlags is not null && getTraceState is not null)
            {
                // if (!ActivityContext.TryParse(traceParent, traceState, out contextLocal)) return null;
                // if (isRemote)
                //     contextLocal = new ActivityContext(contextLocal.TraceId, contextLocal.SpanId, contextLocal.TraceFlags, contextLocal.TraceState, isRemote: true);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse3, null);
                il.Emit(OpCodes.Brfalse, returnNullLabel);

                il.Emit(OpCodes.Ldarg_S, (byte)5);
                il.Emit(OpCodes.Brfalse, readyLabel);

                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, getTraceId, null);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, getSpanId, null);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, getTraceFlags, null);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, getTraceState, null);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Newobj, contextCtor5);
                il.Emit(OpCodes.Stloc, contextLocal);
                il.Emit(OpCodes.Br, readyLabel);
            }
            else
            {
                return false;
            }

            il.MarkLabel(checkExplicitRootLabel);

            // if (explicitRootTraceParent == null) goto readyLabel;
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Brfalse, readyLabel);

            // Parse explicitRootTraceParent via TryParse, then construct
            // new ActivityContext(parsed.TraceId, default(ActivitySpanId), ActivityTraceFlags.None, null, isRemote: false)
            // so root samplers see the explicit trace ID without inventing a parent span.
            if (tryParse4 is not null)
            {
                il.Emit(OpCodes.Ldarg_S, (byte)6);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse4, null);
                il.Emit(OpCodes.Brfalse, returnNullLabel);
            }
            else if (tryParse3 is not null)
            {
                il.Emit(OpCodes.Ldarg_S, (byte)6);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse3, null);
                il.Emit(OpCodes.Brfalse, returnNullLabel);
            }
            else
            {
                return false;
            }

            il.Emit(OpCodes.Ldloca_S, emptySpanIdLocal);
            il.Emit(OpCodes.Initobj, spanIdType);

            il.Emit(OpCodes.Ldloca_S, contextLocal);
            il.EmitCall(OpCodes.Call, getTraceId, null);
            il.Emit(OpCodes.Ldloc, emptySpanIdLocal);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newobj, contextCtor5);
            il.Emit(OpCodes.Stloc, contextLocal);

            il.MarkLabel(readyLabel);
            return true;
        }

        private static bool TryStartCore(
            ActivityRuntime runtime,
            ActivityBackedReservedSpanIdStarter? reservedSpanIdStarter,
            string operationName,
            ITags? tags,
            ISpanContext? parent,
            ISpanContext? activeParent,
            DateTimeOffset? startTime,
            TraceId explicitTraceId,
            ulong explicitSpanId,
            bool traceId128BitGenerationEnabled,
            [NotNullWhen(true)] out ActivityBackingStore? backingStore,
            out ISpanContext? resolvedParent,
            out TraceId traceId,
            out ulong spanId,
            [NotNullWhen(true)] out string? rawTraceId,
            [NotNullWhen(true)] out string? rawSpanId)
        {
            backingStore = null;
            resolvedParent = parent;
            traceId = default;
            spanId = 0;
            rawTraceId = null;
            rawSpanId = null;

            if (explicitSpanId != 0 && reservedSpanIdStarter is null)
            {
                return false;
            }

            var previousCurrent = runtime.GetCurrentActivity();
            if (!TryResolveParentContext(
                    parent,
                    activeParent,
                    previousCurrent,
                    explicitTraceId,
                    out resolvedParent,
                    out var expectedTraceId,
                    out var traceParent,
                    out var traceState,
                    out var isRemote))
            {
                resolvedParent = parent;
                return false;
            }

            // Preserve 64-bit root trace ID generation when 128-bit generation is disabled.
            if (traceParent is null && explicitTraceId == TraceId.Zero && !traceId128BitGenerationEnabled)
            {
                resolvedParent = parent;
                return false;
            }

            var effectiveStartTime = startTime ?? TraceClock.Instance.UtcNow;
            var activityKind = GetActivityKind(tags);
            var explicitRootTraceParent = traceParent is null && explicitTraceId != TraceId.Zero
                ? FormatTraceParent(
                    HexString.ToHexString(explicitTraceId, pad16To32: true, lowerCase: true),
                    "0000000000000001",
                    "00")
                : null;

            if (traceParent is null && explicitTraceId != TraceId.Zero)
            {
                expectedTraceId = explicitTraceId;
            }

            IActivity6? activity6 = null;
            var started = false;

            try
            {
                if (previousCurrent is not null)
                {
                    runtime.SetCurrentActivity(null);
                }

                if (explicitSpanId != 0)
                {
                    if (reservedSpanIdStarter is null
                        || !reservedSpanIdStarter.TryStartReserved(
                            runtime.Source,
                            operationName ?? string.Empty,
                            activityKind,
                            traceParent,
                            traceState,
                            isRemote,
                            explicitRootTraceParent,
                            effectiveStartTime,
                            expectedTraceId,
                            explicitSpanId,
                            runtime.GetCurrentActivity,
                            runtime.SetCurrentActivity,
                            out activity6,
                            out traceId,
                            out spanId,
                            out rawTraceId,
                            out rawSpanId,
                            out started))
                    {
                        resolvedParent = parent;
                        traceId = default;
                        spanId = 0;
                        rawTraceId = null;
                        rawSpanId = null;
                        return false;
                    }
                }
                else
                {
                    var createdActivity = runtime.StartActivity(
                        runtime.Source,
                        operationName ?? string.Empty,
                        activityKind,
                        traceParent,
                        traceState,
                        isRemote,
                        explicitRootTraceParent,
                        effectiveStartTime);

                    if (createdActivity is null || !createdActivity.TryDuckCast<IActivity6>(out activity6))
                    {
                        resolvedParent = parent;
                        return false;
                    }

                    started = true;

                    if (activity6.TraceId is not { Length: 32 } activityTraceId
                        || activity6.SpanId is not { Length: 16 } activitySpanId
                        || !HexString.TryParseTraceId(activityTraceId, out traceId)
                        || traceId == TraceId.Zero
                        || (expectedTraceId != TraceId.Zero && traceId != expectedTraceId)
                        || !HexString.TryParseUInt64(activitySpanId, out spanId)
                        || spanId == 0)
                    {
                        activity6.Stop();

                        resolvedParent = parent;
                        traceId = default;
                        spanId = 0;
                        return false;
                    }

                    rawTraceId = activityTraceId;
                    rawSpanId = activitySpanId;
                }

                backingStore = new ActivityBackingStore(activity6);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unable to create Activity-backed span; using Datadog span storage");

                if (started && activity6 is not null)
                {
                    try
                    {
                        activity6.Stop();
                    }
                    catch
                    {
                        // Best-effort cleanup on fallback.
                    }
                }

                backingStore = null;
                resolvedParent = parent;
                traceId = default;
                spanId = 0;
                rawTraceId = null;
                rawSpanId = null;
                return false;
            }
            finally
            {
                try
                {
                    var safePrevious = FindRunningActivityOrNull(previousCurrent);
                    if (!ReferenceEquals(runtime.GetCurrentActivity(), safePrevious))
                    {
                        runtime.SetCurrentActivity(safePrevious);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error restoring Activity.Current after creating Activity-backed span");
                }
            }
        }

        private static int GetActivityKind(ITags? tags) => tags?.GetTag(Tags.SpanKind) switch
        {
            SpanKinds.Server => (int)ActivityKind.Server,
            SpanKinds.Client => (int)ActivityKind.Client,
            SpanKinds.Producer => (int)ActivityKind.Producer,
            SpanKinds.Consumer => (int)ActivityKind.Consumer,
            _ => (int)ActivityKind.Internal,
        };

        private static bool TryResolveParentContext(
            ISpanContext? parent,
            ISpanContext? activeParent,
            object? ambientActivityObject,
            TraceId explicitTraceId,
            out ISpanContext? resolvedParent,
            out TraceId parentTraceId,
            out string? traceParent,
            out string? traceState,
            out bool isRemote)
        {
            parentTraceId = default;
            traceParent = null;
            traceState = null;
            isRemote = false;

            // 1. Explicit root sentinel
            if (ReferenceEquals(parent, SpanContext.None))
            {
                resolvedParent = SpanContext.None;
                return true;
            }

            // 2. Explicit parent
            if (parent is not null)
            {
                resolvedParent = parent;
                return TryBuildTraceParent(parent, out parentTraceId, out traceParent, out traceState, out isRemote);
            }

            // 3. Active Datadog parent
            if (activeParent is not null)
            {
                resolvedParent = activeParent;
                if (ReferenceEquals(activeParent, SpanContext.None))
                {
                    return true;
                }

                return TryBuildTraceParent(activeParent, out parentTraceId, out traceParent, out traceState, out isRemote);
            }

            // 4. Ambient W3C Activity.Current
            if (ambientActivityObject is not null
                && ambientActivityObject.TryDuckCast<IActivity6>(out var ambientActivity)
                && !ActivityHandlersRegister.IgnoreHandler.ShouldListenTo(ambientActivity.Source.Name, ambientActivity.Source.Version)
                && ambientActivity.TraceId is { Length: 32 } ambientRawTraceId
                && ambientActivity.SpanId is { Length: 16 } ambientRawSpanId
                && HexString.TryParseTraceId(ambientRawTraceId, out var ambientTraceId)
                && ambientTraceId != TraceId.Zero
                && (explicitTraceId == TraceId.Zero || ambientTraceId == explicitTraceId)
                && HexString.TryParseUInt64(ambientRawSpanId, out var ambientSpanId)
                && ambientSpanId != 0)
            {
                var sampled = (ambientActivity.ActivityTraceFlags & ActivityTraceFlags.Recorded) != 0 ? "01" : "00";
                parentTraceId = ambientTraceId;
                traceParent = FormatTraceParent(ambientRawTraceId, ambientRawSpanId, sampled);
                traceState = ambientActivity.TraceStateString;
                isRemote = false;
                resolvedParent = new ReadOnlySpanContext(ambientTraceId, ambientSpanId, serviceName: null);
                return true;
            }

            // 5. Root span
            resolvedParent = null;
            return true;
        }

        private static bool TryBuildTraceParent(
            ISpanContext parent,
            out TraceId parentTraceId,
            [NotNullWhen(true)] out string? traceParent,
            out string? traceState,
            out bool isRemote)
        {
            parentTraceId = default;
            traceParent = null;
            traceState = null;
            isRemote = false;

            if (parent.SpanId == 0)
            {
                return false;
            }

            var sampled = "00";

            if (parent is SpanContext spanContext)
            {
                parentTraceId = spanContext.TraceId128;
                isRemote = spanContext.IsRemote;

                // Read only an already-set sampling priority without triggering premature sampling decisions.
                var samplingPriority = spanContext.TraceContext?.SamplingPriority ?? spanContext.SamplingPriority;
                if (samplingPriority.HasValue && SamplingPriorityValues.IsKeep(samplingPriority.Value))
                {
                    sampled = "01";
                }

                if (!StringUtil.IsNullOrEmpty(spanContext.AdditionalW3CTraceState))
                {
                    traceState = spanContext.AdditionalW3CTraceState;
                }
            }
            else if (parent is ReadOnlySpanContext readOnlyContext)
            {
                parentTraceId = readOnlyContext.TraceId128;
            }
            else
            {
                parentTraceId = (TraceId)parent.TraceId;
            }

            if (parentTraceId == TraceId.Zero)
            {
                return false;
            }

            // Always format numeric TraceId128 (32 lowercase hex chars) and SpanId (16 lowercase hex chars)
            // at W3C widths so 64-bit B3 parents (16-char RawTraceId) produce a valid W3C traceparent.
            var rawTraceId = HexString.ToHexString(parentTraceId, pad16To32: true, lowerCase: true);
            var rawSpanId = HexString.ToHexString(parent.SpanId, lowerCase: true);
            traceParent = FormatTraceParent(rawTraceId, rawSpanId, sampled);
            return true;
        }

        private static string FormatTraceParent(string rawTraceId, string rawSpanId, string sampled)
        {
#if NET6_0_OR_GREATER
            return string.Create(null, stackalloc char[64], $"00-{rawTraceId}-{rawSpanId}-{sampled}");
#else
            return $"00-{rawTraceId}-{rawSpanId}-{sampled}";
#endif
        }

        private static ActivityRuntime? InitializeRuntime()
        {
            IDisposable? disposableListener = null;
            try
            {
                var activityType = Type.GetType("System.Diagnostics.Activity, System.Diagnostics.DiagnosticSource", throwOnError: false);
                if (activityType?.Assembly.GetName().Version is not { Major: >= 6 })
                {
                    return null;
                }

                var assembly = activityType.Assembly;
                var activitySourceType = assembly.GetType("System.Diagnostics.ActivitySource", throwOnError: false);
                var activityListenerType = assembly.GetType("System.Diagnostics.ActivityListener", throwOnError: false);
                var activityCreationOptionsType = assembly.GetType("System.Diagnostics.ActivityCreationOptions`1", throwOnError: false);
                var activitySamplingResultType = assembly.GetType("System.Diagnostics.ActivitySamplingResult", throwOnError: false);
                var activityContextType = assembly.GetType("System.Diagnostics.ActivityContext", throwOnError: false);
                var sampleActivityType = assembly.GetType("System.Diagnostics.SampleActivity`1", throwOnError: false);
                var activityKindType = assembly.GetType("System.Diagnostics.ActivityKind", throwOnError: false);
                var activityLinkType = assembly.GetType("System.Diagnostics.ActivityLink", throwOnError: false);
                var activityEventType = assembly.GetType("System.Diagnostics.ActivityEvent", throwOnError: false);
                var activityTagsCollectionType = assembly.GetType("System.Diagnostics.ActivityTagsCollection", throwOnError: false);
                var activityIdFormatType = assembly.GetType("System.Diagnostics.ActivityIdFormat", throwOnError: false);

                if (activitySourceType is null
                    || activityListenerType is null
                    || activityCreationOptionsType is null
                    || activitySamplingResultType is null
                    || activityContextType is null
                    || sampleActivityType is null
                    || activityKindType is null
                    || activityLinkType is null
                    || activityEventType is null
                    || activityTagsCollectionType is null)
                {
                    return null;
                }

                var getCurrent = BuildGetCurrentDelegate(activityType);
                var setCurrent = BuildSetCurrentDelegate(activityType);
                var getParent = BuildGetParentDelegate(activityType);
                var isStopped = BuildIsStoppedDelegate(activityType);
                var startActivity = BuildStartActivityDelegate(activitySourceType, activityKindType, activityContextType, activityLinkType);
                var addEvent = BuildAddEventDelegate(activityType, activityEventType, activityTagsCollectionType);

                if (getCurrent is null || setCurrent is null || getParent is null || isStopped is null || startActivity is null || addEvent is null)
                {
                    return null;
                }

                var emptyEvents = CaptureSharedEmptyEvents(activityType, out var probeActivity);

                var listener = Activator.CreateInstance(activityListenerType);
                if (listener is null || !listener.TryDuckCast<IActivityListener>(out var listenerProxy))
                {
                    return null;
                }

                disposableListener = listener as IDisposable;

                var onSampleMethod = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnSample), BindingFlags.Static | BindingFlags.Public);
                var onSampleUsingParentIdMethod = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnSampleUsingParentId), BindingFlags.Static | BindingFlags.Public);
                var onShouldListenToMethod = typeof(ActivityBackedFactory).GetMethod(nameof(OnShouldListenTo), BindingFlags.Static | BindingFlags.Public);
                var addActivityListenerMethod = activitySourceType.GetMethod("AddActivityListener", BindingFlags.Static | BindingFlags.Public);

                if (onSampleMethod is null
                    || onSampleUsingParentIdMethod is null
                    || onShouldListenToMethod is null
                    || addActivityListenerMethod is null)
                {
                    disposableListener?.Dispose();
                    return null;
                }

                listenerProxy.Sample = ActivityListenerDelegatesBuilder.CreateOnSampleDelegate(
                    activitySamplingResultType,
                    activityCreationOptionsType,
                    activityContextType,
                    sampleActivityType,
                    onSampleMethod);
                listenerProxy.SampleUsingParentId = ActivityListenerDelegatesBuilder.CreateOnSampleUsingParentIdDelegate(
                    activitySamplingResultType,
                    activityCreationOptionsType,
                    sampleActivityType,
                    onSampleUsingParentIdMethod);
                listenerProxy.ShouldListenTo = ActivityListenerDelegatesBuilder.CreateOnShouldListenToDelegate(
                    activitySourceType,
                    onShouldListenToMethod);

                addActivityListenerMethod.Invoke(null, [listener]);

                var source = Activator.CreateInstance(activitySourceType, [ActivityBackingStore.SourceName, null]);
                if (source is null)
                {
                    disposableListener?.Dispose();
                    return null;
                }

                var reservedSpanIdStarter = ActivityBackedReservedSpanIdStarter.TryCreate(
                    source,
                    probeActivity,
                    activitySourceType,
                    activityKindType,
                    activityContextType,
                    activityLinkType,
                    activityIdFormatType);

                return new ActivityRuntime(activityType, source, listener, getCurrent, setCurrent, getParent, isStopped, startActivity, reservedSpanIdStarter, addEvent, emptyEvents);
            }
            catch (Exception ex)
            {
                disposableListener?.Dispose();
                Log.Error(ex, "Unable to initialize ActivityBackedFactory; Activity-backed spans will fall back to standard Span storage");
                return null;
            }
        }

        private static Func<object?>? BuildGetCurrentDelegate(Type activityType)
        {
            var getMethod = activityType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetMethod;
            if (getMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedGetCurrent",
                typeof(object),
                Type.EmptyTypes,
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);
            var il = dynMethod.GetILGenerator();
            il.EmitCall(OpCodes.Call, getMethod, null);
            il.Emit(OpCodes.Ret);
            return (Func<object?>)dynMethod.CreateDelegate(typeof(Func<object?>));
        }

        private static Action<object?>? BuildSetCurrentDelegate(Type activityType)
        {
            var setMethod = activityType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.SetMethod;
            if (setMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedSetCurrent",
                typeof(void),
                [typeof(object)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);
            var il = dynMethod.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activityType);
            il.EmitCall(OpCodes.Call, setMethod, null);
            il.Emit(OpCodes.Ret);
            return (Action<object?>)dynMethod.CreateDelegate(typeof(Action<object?>));
        }

        private static Func<object, object?>? BuildGetParentDelegate(Type activityType)
        {
            var getMethod = activityType.GetProperty("Parent", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            if (getMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedGetParent",
                typeof(object),
                [typeof(object)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);
            var il = dynMethod.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activityType);
            il.EmitCall(OpCodes.Callvirt, getMethod, null);
            il.Emit(OpCodes.Ret);
            return (Func<object, object?>)dynMethod.CreateDelegate(typeof(Func<object, object?>));
        }

        private static Func<object, bool>? BuildIsStoppedDelegate(Type activityType)
        {
            // DiagnosticSource 7+ exposes public Activity.IsStopped; DiagnosticSource 6 uses private Activity.IsFinished.
            var boolGetter = activityType.GetProperty("IsStopped", BindingFlags.Public | BindingFlags.Instance)?.GetMethod
                ?? activityType.GetProperty("IsFinished", BindingFlags.NonPublic | BindingFlags.Instance)?.GetMethod;

            if (boolGetter is not null && boolGetter.ReturnType == typeof(bool))
            {
                var dynMethod = new DynamicMethod(
                    "ActivityBackedIsStopped",
                    typeof(bool),
                    [typeof(object)],
                    typeof(ActivityBackedFactory).Module,
                    skipVisibility: true);
                var il = dynMethod.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, activityType);
                il.EmitCall(OpCodes.Callvirt, boolGetter, null);
                il.Emit(OpCodes.Ret);
                return (Func<object, bool>)dynMethod.CreateDelegate(typeof(Func<object, bool>));
            }

            // Defensive fallback if neither property exists: check Duration != TimeSpan.Zero.
            var durationGetter = activityType.GetProperty("Duration", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            var ticksGetter = typeof(TimeSpan).GetProperty(nameof(TimeSpan.Ticks), BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            if (durationGetter is null || ticksGetter is null)
            {
                return null;
            }

            var fallbackMethod = new DynamicMethod(
                "ActivityBackedIsStoppedFallback",
                typeof(bool),
                [typeof(object)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);
            var fallbackIl = fallbackMethod.GetILGenerator();
            var durationLocal = fallbackIl.DeclareLocal(typeof(TimeSpan));
            fallbackIl.Emit(OpCodes.Ldarg_0);
            fallbackIl.Emit(OpCodes.Castclass, activityType);
            fallbackIl.EmitCall(OpCodes.Callvirt, durationGetter, null);
            fallbackIl.Emit(OpCodes.Stloc, durationLocal);
            fallbackIl.Emit(OpCodes.Ldloca_S, durationLocal);
            fallbackIl.EmitCall(OpCodes.Call, ticksGetter, null);
            fallbackIl.Emit(OpCodes.Ldc_I4_0);
            fallbackIl.Emit(OpCodes.Conv_I8);
            fallbackIl.Emit(OpCodes.Cgt_Un);
            fallbackIl.Emit(OpCodes.Ret);
            return (Func<object, bool>)fallbackMethod.CreateDelegate(typeof(Func<object, bool>));
        }

        private static StartActivityDelegate? BuildStartActivityDelegate(
            Type activitySourceType,
            Type activityKindType,
            Type activityContextType,
            Type activityLinkType)
        {
            var tagsType = typeof(IEnumerable<KeyValuePair<string, object?>>);
            var linksType = typeof(IEnumerable<>).MakeGenericType(activityLinkType);
            var startActivityMethod = activitySourceType.GetMethod(
                "StartActivity",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(string), activityKindType, activityContextType, tagsType, linksType, typeof(DateTimeOffset)],
                modifiers: null);

            if (startActivityMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedStartActivity",
                typeof(object),
                [typeof(object), typeof(string), typeof(int), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(DateTimeOffset)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);

            var il = dynMethod.GetILGenerator();
            var contextLocal = il.DeclareLocal(activityContextType);
            var callStartLabel = il.DefineLabel();
            var returnNullLabel = il.DefineLabel();

            if (!TryEmitParentContextSetup(il, activityContextType, contextLocal, callStartLabel, returnNullLabel))
            {
                return null;
            }

            // return ((ActivitySource)source).StartActivity(operationName, (ActivityKind)activityKind, contextLocal, null, null, startTime);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activitySourceType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, contextLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.EmitCall(OpCodes.Callvirt, startActivityMethod, null);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(returnNullLabel);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);

            return (StartActivityDelegate)dynMethod.CreateDelegate(typeof(StartActivityDelegate));
        }

        private static AddEventDelegate? BuildAddEventDelegate(
            Type activityType,
            Type activityEventType,
            Type activityTagsCollectionType)
        {
            var activityTagsCollectionCtor = activityTagsCollectionType.GetConstructor(
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(IEnumerable<KeyValuePair<string, object?>>)],
                modifiers: null);
            var activityEventCtor = activityEventType.GetConstructor(
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(string), typeof(DateTimeOffset), activityTagsCollectionType],
                modifiers: null);
            var addEventMethod = activityType.GetMethod(
                "AddEvent",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [activityEventType],
                modifiers: null);

            if (activityTagsCollectionCtor is null || activityEventCtor is null || addEventMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedAddEvent",
                typeof(void),
                [typeof(object), typeof(string), typeof(DateTimeOffset), typeof(IEnumerable<KeyValuePair<string, object>>)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);

            var il = dynMethod.GetILGenerator();
            var nullTagsLabel = il.DefineLabel();
            var createEventLabel = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activityType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse_S, nullTagsLabel);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Newobj, activityTagsCollectionCtor);
            il.Emit(OpCodes.Br_S, createEventLabel);

            il.MarkLabel(nullTagsLabel);
            il.Emit(OpCodes.Ldnull);

            il.MarkLabel(createEventLabel);
            il.Emit(OpCodes.Newobj, activityEventCtor);
            il.EmitCall(OpCodes.Callvirt, addEventMethod, null);

            if (addEventMethod.ReturnType != typeof(void))
            {
                il.Emit(OpCodes.Pop);
            }

            il.Emit(OpCodes.Ret);

            return (AddEventDelegate)dynMethod.CreateDelegate(typeof(AddEventDelegate));
        }

        private static object? CaptureSharedEmptyEvents(Type activityType, out object? probeActivity)
        {
            const string probeOperationName = "Datadog.Trace.EmptyEventsProbe";
            var probe1 = Activator.CreateInstance(activityType, [probeOperationName]);
            probeActivity = probe1;
            var probe2 = Activator.CreateInstance(activityType, [probeOperationName]);
            if (probe1 is null
                || probe2 is null
                || !probe1.TryDuckCast<IActivity5>(out var activity1)
                || !probe2.TryDuckCast<IActivity5>(out var activity2))
            {
                return null;
            }

            var events1 = activity1.Events;
            var events2 = activity2.Events;
            return events1 is not null && ReferenceEquals(events1, events2) ? events1 : null;
        }

        private static DetachedRestoreEntry? PruneDetachedRestoreEntries(
            DetachedRestoreEntry? node,
            ActivityBackingStore removeStore,
            int depth)
        {
            if (node is null || depth >= MaxParentWalkDepth)
            {
                return null;
            }

            var next = PruneDetachedRestoreEntries(node.Next, removeStore, depth + 1);
            if (ReferenceEquals(node.Store, removeStore)
                || node.Store.ActivityObject is not { } activityObject
                || IsActivityStopped(activityObject))
            {
                return next;
            }

            return ReferenceEquals(next, node.Next)
                ? node
                : new DetachedRestoreEntry(node.Store, node.RestoreActivity, next);
        }

        private static DetachedRestoreEntry? RemoveAndPruneDetachedRestoreEntries(
            DetachedRestoreEntry? node,
            ActivityBackingStore targetStore,
            int depth,
            ref bool matched,
            ref object? found)
        {
            if (node is null || depth >= MaxParentWalkDepth)
            {
                return null;
            }

            if (!matched && ReferenceEquals(node.Store, targetStore))
            {
                matched = true;
                found = node.RestoreActivity;
                return PruneDetachedRestoreEntries(node.Next, targetStore, depth + 1);
            }

            var next = RemoveAndPruneDetachedRestoreEntries(node.Next, targetStore, depth + 1, ref matched, ref found);
            if (node.Store.ActivityObject is not { } activityObject || IsActivityStopped(activityObject))
            {
                return next;
            }

            return ReferenceEquals(next, node.Next)
                ? node
                : new DetachedRestoreEntry(node.Store, node.RestoreActivity, next);
        }

        private sealed class ActivityRuntime
        {
            internal ActivityRuntime(
                Type activityType,
                object source,
                object listener,
                Func<object?> getCurrentActivity,
                Action<object?> setCurrentActivity,
                Func<object, object?> getParentActivity,
                Func<object, bool> isActivityStopped,
                StartActivityDelegate startActivity,
                ActivityBackedReservedSpanIdStarter? reservedSpanIdStarter,
                AddEventDelegate addEvent,
                object? emptyEvents)
            {
                ActivityType = activityType;
                Source = source;
                Listener = listener;
                GetCurrentActivity = getCurrentActivity;
                SetCurrentActivity = setCurrentActivity;
                GetParentActivity = getParentActivity;
                IsActivityStopped = isActivityStopped;
                StartActivity = startActivity;
                ReservedSpanIdStarter = reservedSpanIdStarter;
                AddEvent = addEvent;
                EmptyEvents = emptyEvents;
            }

            internal Type ActivityType { get; }

            internal object Source { get; }

            internal object Listener { get; }

            internal Func<object?> GetCurrentActivity { get; }

            internal Action<object?> SetCurrentActivity { get; }

            internal Func<object, object?> GetParentActivity { get; }

            internal Func<object, bool> IsActivityStopped { get; }

            internal StartActivityDelegate StartActivity { get; }

            internal ActivityBackedReservedSpanIdStarter? ReservedSpanIdStarter { get; }

            internal AddEventDelegate AddEvent { get; }

            internal object? EmptyEvents { get; }
        }

        private sealed class DetachedRestoreEntry
        {
            public DetachedRestoreEntry(ActivityBackingStore store, object? restoreActivity, DetachedRestoreEntry? next)
            {
                Store = store;
                RestoreActivity = restoreActivity;
                Next = next;
            }

            public ActivityBackingStore Store { get; }

            public object? RestoreActivity { get; }

            public DetachedRestoreEntry? Next { get; }
        }
    }
}
