// <copyright file="SpanExtensionsSetUserIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.ComponentModel;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation.Proxies;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.ManualInstrumentation.Extensions;

/// <summary>
/// System.Void Datadog.Trace.SpanExtensions::SetUser(Datadog.Trace.ISpan,System.String,System.String,System.String,System.Boolean,System.String,System.String,System.String) calltarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = "Datadog.Trace.Manual",
    TypeName = "Datadog.Trace.SpanExtensions",
    MethodName = "SetUser",
    ReturnTypeName = ClrNames.Void,
    ParameterTypeNames = new[] { "Datadog.Trace.ISpan", ClrNames.String, ClrNames.String, ClrNames.String, ClrNames.Bool, ClrNames.String, ClrNames.String, ClrNames.String },
    MinimumVersion = ManualInstrumentationConstants.MinVersion,
    MaximumVersion = ManualInstrumentationConstants.MaxVersion,
    IntegrationName = ManualInstrumentationConstants.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SpanExtensionsSetUserIntegration
{
    internal static CallTargetState OnMethodBegin<TTarget, TSpan>(ref TSpan span, string? email, string? name, string id, bool propagateId, string? sessionId, string? role, string? scope)
    {
        TelemetryFactory.Metrics.Record(PublicApiUsage.SpanExtensions_SetUser);
        if (!string.IsNullOrEmpty(id))
        {
            // Unwrap the public manual API before resolving the internal storage implementation.
            var realSpan = TraceSpan.TryGet((span is IDuckType duck ? duck.Instance : span) as ISpan);

            realSpan?.SetUser(
                new UserDetails(id)
                {
                    Email = email,
                    Name = name,
                    PropagateId = propagateId,
                    SessionId = sessionId,
                    Role = role,
                    Scope = scope
                });
        }

        return CallTargetState.GetDefault();
    }
}
