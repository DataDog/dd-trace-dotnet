// <copyright file="ActivityBackedFactory.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal static class ActivityBackedFactory
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ActivityBackedFactory));
        private static readonly Lazy<ActivityRuntime?> Runtime = new(InitializeRuntime);

        private delegate object? StartActivityDelegate(
            object source,
            string operationName,
            string? traceParent,
            string? traceState,
            bool isRemote,
            DateTimeOffset startTime);

        public static bool OnShouldListenTo<T>(T source)
            where T : ISource
            => string.Equals(source.Name, ActivityBackingStore.SourceName, StringComparison.Ordinal);

        internal static object? GetCurrentActivity() => Runtime.Value?.GetCurrentActivity();

        internal static void SetCurrentActivity(object? activity) => Runtime.Value?.SetCurrentActivity(activity);

        internal static bool TryStart(
            string operationName,
            ISpanContext? parent,
            ISpanContext? activeParent,
            DateTimeOffset? startTime,
            TraceId explicitTraceId,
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

            if (explicitTraceId != TraceId.Zero && (parent is null || ReferenceEquals(parent, SpanContext.None)))
            {
                return false;
            }

            var runtime = Runtime.Value;
            if (runtime is null)
            {
                return false;
            }

            var previousCurrent = runtime.GetCurrentActivity();
            ResolveParentContext(
                parent,
                activeParent,
                previousCurrent,
                out resolvedParent,
                out var traceParent,
                out var traceState,
                out var isRemote);

            var effectiveStartTime = startTime ?? TraceClock.Instance.UtcNow;
            IActivity6? activity6 = null;

            try
            {
                if (previousCurrent is not null)
                {
                    runtime.SetCurrentActivity(null);
                }

                var createdActivity = runtime.StartActivity(
                    runtime.Source,
                    operationName ?? string.Empty,
                    traceParent,
                    traceState,
                    isRemote,
                    effectiveStartTime);

                if (createdActivity is null || !createdActivity.TryDuckCast<IActivity6>(out activity6))
                {
                    resolvedParent = parent;
                    return false;
                }

                if (activity6.TraceId is not { } activityTraceId
                    || activity6.SpanId is not { } activitySpanId
                    || !HexString.TryParseTraceId(activityTraceId, out traceId)
                    || traceId == TraceId.Zero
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
                backingStore = new ActivityBackingStore(activity6);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unable to create Activity-backed span; using Datadog span storage");

                if (activity6 is not null)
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
                if (!ReferenceEquals(runtime.GetCurrentActivity(), previousCurrent))
                {
                    runtime.SetCurrentActivity(previousCurrent);
                }
            }
        }

        private static void ResolveParentContext(
            ISpanContext? parent,
            ISpanContext? activeParent,
            object? ambientActivityObject,
            out ISpanContext? resolvedParent,
            out string? traceParent,
            out string? traceState,
            out bool isRemote)
        {
            traceParent = null;
            traceState = null;
            isRemote = false;

            // 1. Explicit root sentinel
            if (ReferenceEquals(parent, SpanContext.None))
            {
                resolvedParent = SpanContext.None;
                return;
            }

            // 2. Explicit parent
            if (parent is not null)
            {
                resolvedParent = parent;
                TryBuildTraceParent(parent, out traceParent, out traceState, out isRemote);
                return;
            }

            // 3. Active Datadog parent
            if (activeParent is not null)
            {
                resolvedParent = activeParent;
                if (!ReferenceEquals(activeParent, SpanContext.None))
                {
                    TryBuildTraceParent(activeParent, out traceParent, out traceState, out isRemote);
                }

                return;
            }

            // 4. Ambient W3C Activity.Current
            if (ambientActivityObject is not null
                && ambientActivityObject.TryDuckCast<IActivity6>(out var ambientActivity)
                && !ActivityHandlersRegister.IgnoreHandler.ShouldListenTo(ambientActivity.Source.Name, ambientActivity.Source.Version)
                && ambientActivity.TraceId is { Length: 32 } ambientRawTraceId
                && ambientActivity.SpanId is { Length: 16 } ambientRawSpanId
                && HexString.TryParseTraceId(ambientRawTraceId, out var ambientTraceId)
                && ambientTraceId != TraceId.Zero
                && HexString.TryParseUInt64(ambientRawSpanId, out var ambientSpanId)
                && ambientSpanId != 0)
            {
                var sampled = (ambientActivity.ActivityTraceFlags & ActivityTraceFlags.Recorded) != 0 ? "01" : "00";
                traceParent = FormatTraceParent(ambientRawTraceId, ambientRawSpanId, sampled);
                traceState = ambientActivity.TraceStateString;
                isRemote = false;
                resolvedParent = new ReadOnlySpanContext(ambientTraceId, ambientSpanId, serviceName: null);
                return;
            }

            // 5. Root span
            resolvedParent = null;
        }

        private static void TryBuildTraceParent(
            ISpanContext parent,
            out string? traceParent,
            out string? traceState,
            out bool isRemote)
        {
            traceParent = null;
            traceState = null;
            isRemote = false;

            if (parent.SpanId == 0)
            {
                return;
            }

            string rawTraceId;
            string rawSpanId;
            string sampled = "00";

            if (parent is SpanContext spanContext)
            {
                if (spanContext.TraceId128 == TraceId.Zero)
                {
                    return;
                }

                rawTraceId = spanContext.RawTraceId;
                rawSpanId = spanContext.RawSpanId;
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
                if (readOnlyContext.TraceId128 == TraceId.Zero)
                {
                    return;
                }

                rawTraceId = HexString.ToHexString(readOnlyContext.TraceId128);
                rawSpanId = HexString.ToHexString(readOnlyContext.SpanId);
            }
            else
            {
                if (parent.TraceId == 0)
                {
                    return;
                }

                rawTraceId = HexString.ToHexString((TraceId)parent.TraceId);
                rawSpanId = HexString.ToHexString(parent.SpanId);
            }

            traceParent = FormatTraceParent(rawTraceId, rawSpanId, sampled);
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

                if (activitySourceType is null
                    || activityListenerType is null
                    || activityCreationOptionsType is null
                    || activitySamplingResultType is null
                    || activityContextType is null
                    || sampleActivityType is null
                    || activityKindType is null
                    || activityLinkType is null)
                {
                    return null;
                }

                if (Activator.CreateInstance(activityType, "operationName").TryDuckCast<IActivityFormat>(out var activityFormat))
                {
                    activityFormat.DefaultIdFormat = ActivityIdFormat.W3C;
                }

                var getCurrent = BuildGetCurrentDelegate(activityType);
                var setCurrent = BuildSetCurrentDelegate(activityType);
                var startActivity = BuildStartActivityDelegate(activitySourceType, activityKindType, activityContextType, activityLinkType);

                if (getCurrent is null || setCurrent is null || startActivity is null)
                {
                    return null;
                }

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

                return new ActivityRuntime(source, listener, getCurrent, setCurrent, startActivity);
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

            var activityContextByRef = activityContextType.MakeByRefType();

            // DiagnosticSource 7+ provides TryParse(string?, string?, bool, out ActivityContext).
            // DiagnosticSource 6 provides TryParse(string?, string?, out ActivityContext) + 5-arg ctor for isRemote.
            var tryParse4 = activityContextType.GetMethod(
                "TryParse",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                [typeof(string), typeof(string), typeof(bool), activityContextByRef],
                modifiers: null);

            var dynMethod = new DynamicMethod(
                "ActivityBackedStartActivity",
                typeof(object),
                [typeof(object), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(DateTimeOffset)],
                typeof(ActivityBackedFactory).Module,
                skipVisibility: true);

            var il = dynMethod.GetILGenerator();
            var contextLocal = il.DeclareLocal(activityContextType);
            var callStartLabel = il.DefineLabel();

            // Initialize parentContext = default(ActivityContext)
            il.Emit(OpCodes.Ldloca_S, contextLocal);
            il.Emit(OpCodes.Initobj, activityContextType);

            // if (traceParent == null) goto callStartLabel;
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Brfalse_S, callStartLabel);

            if (tryParse4 is not null)
            {
                // ActivityContext.TryParse(traceParent, traceState, isRemote, out contextLocal)
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse4, null);
                il.Emit(OpCodes.Pop);
            }
            else
            {
                var tryParse3 = activityContextType.GetMethod(
                    "TryParse",
                    BindingFlags.Public | BindingFlags.Static,
                    binder: null,
                    [typeof(string), typeof(string), activityContextByRef],
                    modifiers: null);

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

                if (tryParse3 is null
                    || contextCtor5 is null
                    || getTraceId is null
                    || getSpanId is null
                    || getTraceFlags is null
                    || getTraceState is null)
                {
                    return null;
                }

                // if (ActivityContext.TryParse(traceParent, traceState, out contextLocal) && isRemote)
                //     contextLocal = new ActivityContext(contextLocal.TraceId, contextLocal.SpanId, contextLocal.TraceFlags, contextLocal.TraceState, isRemote: true);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloca_S, contextLocal);
                il.EmitCall(OpCodes.Call, tryParse3, null);
                il.Emit(OpCodes.Brfalse_S, callStartLabel);

                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Brfalse_S, callStartLabel);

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
            }

            il.MarkLabel(callStartLabel);

            // return ((ActivitySource)source).StartActivity(operationName, ActivityKind.Internal, contextLocal, null, null, startTime);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activitySourceType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, contextLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.EmitCall(OpCodes.Callvirt, startActivityMethod, null);
            il.Emit(OpCodes.Ret);

            return (StartActivityDelegate)dynMethod.CreateDelegate(typeof(StartActivityDelegate));
        }

        private sealed class ActivityRuntime
        {
            internal ActivityRuntime(
                object source,
                object listener,
                Func<object?> getCurrentActivity,
                Action<object?> setCurrentActivity,
                StartActivityDelegate startActivity)
            {
                Source = source;
                Listener = listener;
                GetCurrentActivity = getCurrentActivity;
                SetCurrentActivity = setCurrentActivity;
                StartActivity = startActivity;
            }

            internal object Source { get; }

            internal object Listener { get; }

            internal Func<object?> GetCurrentActivity { get; }

            internal Action<object?> SetCurrentActivity { get; }

            internal StartActivityDelegate StartActivity { get; }
        }
    }
}
