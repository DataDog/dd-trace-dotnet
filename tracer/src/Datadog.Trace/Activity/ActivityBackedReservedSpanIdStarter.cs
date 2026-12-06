// <copyright file="ActivityBackedReservedSpanIdStarter.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal sealed class ActivityBackedReservedSpanIdStarter
    {
        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor<ActivityBackedReservedSpanIdStarter>();

        private readonly CreateActivityDelegate _createActivity;
        private readonly IActivitySourceStart _sourceStart;

        [TestingAndPrivateOnly]
        internal ActivityBackedReservedSpanIdStarter(
            CreateActivityDelegate createActivity,
            IActivitySourceStart sourceStart)
        {
            _createActivity = createActivity;
            _sourceStart = sourceStart;
        }

        internal delegate object? CreateActivityDelegate(
            object source,
            string operationName,
            int activityKind,
            string? traceParent,
            string? traceState,
            bool isRemote,
            string? explicitRootTraceParent);

        internal static ActivityBackedReservedSpanIdStarter? TryCreate(
            object source,
            object? probeActivity,
            Type activitySourceType,
            Type activityKindType,
            Type activityContextType,
            Type activityLinkType,
            Type? activityIdFormatType)
        {
            try
            {
                if (activityIdFormatType is null)
                {
                    Log.Warning("System.Diagnostics.ActivityIdFormat was not found; reserved span IDs will fall back to standard Span storage.");
                    return null;
                }

                if (probeActivity is null)
                {
                    Log.Warning("Unable to create probe Activity for reserved span IDs; reserved span IDs will fall back to standard Span storage.");
                    return null;
                }

                var createActivity = BuildCreateActivityDelegate(
                    activitySourceType,
                    activityKindType,
                    activityContextType,
                    activityLinkType,
                    activityIdFormatType);

                if (createActivity is null)
                {
                    Log.Warning("Unable to bind ActivitySource.CreateActivity; reserved span IDs will fall back to standard Span storage.");
                    return null;
                }

                if (!source.TryDuckCast<IActivitySourceStart>(out var sourceStart))
                {
                    Log.Warning("Unable to bind ActivitySource.NotifyActivityStart; reserved span IDs will fall back to standard Span storage.");
                    return null;
                }

                if (!probeActivity.TryDuckCast<IActivityStart>(out _)
                    || !probeActivity.TryDuckCast<IActivity6>(out _))
                {
                    Log.Warning("Unable to bind private Activity start members; reserved span IDs will fall back to standard Span storage.");
                    return null;
                }

                return new ActivityBackedReservedSpanIdStarter(createActivity, sourceStart);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unable to initialize reserved span ID starter; reserved span IDs will fall back to standard Span storage.");
                return null;
            }
        }

        internal bool TryStartReserved(
            object source,
            string operationName,
            int activityKind,
            string? traceParent,
            string? traceState,
            bool isRemote,
            string? explicitRootTraceParent,
            DateTimeOffset effectiveStartTime,
            TraceId expectedTraceId,
            ulong explicitSpanId,
            Func<object?> getCurrentActivity,
            Action<object?> setCurrentActivity,
            [NotNullWhen(true)] out IActivity6? activity6,
            out TraceId traceId,
            out ulong spanId,
            [NotNullWhen(true)] out string? rawTraceId,
            [NotNullWhen(true)] out string? rawSpanId,
            out bool started)
        {
            activity6 = null;
            traceId = default;
            spanId = 0;
            rawTraceId = null;
            rawSpanId = null;
            started = false;

            // Ordering dependency: CreateActivity runs listener sampling before returning an
            // unstarted Activity. The supplied trace ID is already visible to samplers; the
            // reserved span ID is installed below before notifying ActivityStarted observers.
            var createdActivity = _createActivity(
                source,
                operationName,
                activityKind,
                traceParent,
                traceState,
                isRemote,
                explicitRootTraceParent);

            if (createdActivity is null
                || !createdActivity.TryDuckCast<IActivity6>(out activity6)
                || !createdActivity.TryDuckCast<IActivityStart>(out var activityStart))
            {
                activity6 = null;
                return false;
            }

            var expectedSpanId = HexString.ToHexString(explicitSpanId, lowerCase: true);

            // Activity.Start rejects an already-assigned span ID. Reproduce its W3C start
            // sequence for reserved IDs so every ActivityStarted observer sees the final
            // trace ID, span ID, Activity.Id, start time, kind, and Activity.Current.
            activity6.SetStartTime(effectiveStartTime.UtcDateTime);
            activityStart.PreviousActiveActivity = getCurrentActivity();
            activityStart.GenerateW3CId();
            activity6.SpanId = expectedSpanId;

            if (activity6.RawId is not null)
            {
                activity6.RawId = null;
            }

            // Validate final W3C identity (32-char trace ID and 16-char span ID) before publishing
            // Activity.Current or firing ActivityStarted so an invalid/mismatched Activity never notifies listeners.
            if (activity6.TraceId is not { Length: 32 } activityTraceId
                || activity6.SpanId is not { Length: 16 } activitySpanId
                || !string.Equals(activitySpanId, expectedSpanId, StringComparison.Ordinal)
                || !HexString.TryParseTraceId(activityTraceId, out traceId)
                || traceId == TraceId.Zero
                || (expectedTraceId != TraceId.Zero && traceId != expectedTraceId)
                || !HexString.TryParseUInt64(activitySpanId, out spanId)
                || spanId != explicitSpanId)
            {
                activity6 = null;
                traceId = default;
                spanId = 0;
                return false;
            }

            rawTraceId = activityTraceId;
            rawSpanId = activitySpanId;

            setCurrentActivity(createdActivity);
            started = true;
            _sourceStart.NotifyActivityStart(createdActivity);
            return true;
        }

        private static CreateActivityDelegate? BuildCreateActivityDelegate(
            Type activitySourceType,
            Type activityKindType,
            Type activityContextType,
            Type activityLinkType,
            Type activityIdFormatType)
        {
            if (!activityIdFormatType.IsEnum || !Enum.IsDefined(activityIdFormatType, nameof(ActivityIdFormat.W3C)))
            {
                return null;
            }

            var w3cFormatValue = Convert.ToInt32(
                Enum.Parse(activityIdFormatType, nameof(ActivityIdFormat.W3C)),
                CultureInfo.InvariantCulture);

            var tagsType = typeof(IEnumerable<KeyValuePair<string, object?>>);
            var linksType = typeof(IEnumerable<>).MakeGenericType(activityLinkType);
            var createActivityMethod = activitySourceType.GetMethod(
                "CreateActivity",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(string), activityKindType, activityContextType, tagsType, linksType, activityIdFormatType],
                modifiers: null);

            if (createActivityMethod is null)
            {
                return null;
            }

            var dynMethod = new DynamicMethod(
                "ActivityBackedCreateActivity",
                typeof(object),
                [typeof(object), typeof(string), typeof(int), typeof(string), typeof(string), typeof(bool), typeof(string)],
                typeof(ActivityBackedReservedSpanIdStarter).Module,
                skipVisibility: true);

            var il = dynMethod.GetILGenerator();
            var contextLocal = il.DeclareLocal(activityContextType);
            var callCreateLabel = il.DefineLabel();
            var returnNullLabel = il.DefineLabel();

            if (!ActivityBackedFactory.TryEmitParentContextSetup(
                    il,
                    activityContextType,
                    contextLocal,
                    callCreateLabel,
                    returnNullLabel))
            {
                return null;
            }

            // return ((ActivitySource)source).CreateActivity(operationName, (ActivityKind)activityKind, contextLocal, null, null, ActivityIdFormat.W3C);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, activitySourceType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, contextLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldc_I4, w3cFormatValue);
            il.EmitCall(OpCodes.Callvirt, createActivityMethod, null);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(returnNullLabel);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);

            return (CreateActivityDelegate)dynMethod.CreateDelegate(typeof(CreateActivityDelegate));
        }
    }
}
