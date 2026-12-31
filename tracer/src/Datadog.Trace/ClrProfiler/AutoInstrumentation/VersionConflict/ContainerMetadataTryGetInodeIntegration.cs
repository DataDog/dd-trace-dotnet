// <copyright file="ContainerMetadataTryGetInodeIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.Util;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.VersionConflict;

/// <summary>
/// System.Boolean Datadog.Trace.PlatformHelpers.ContainerMetadata::TryGetInode(System.String,System.Int64&amp;) calltarget instrumentation
/// </summary>
[InstrumentMethod(
    AssemblyName = "Datadog.Trace",
    TypeName = "Datadog.Trace.PlatformHelpers.ContainerMetadata",
    MethodName = "TryGetInode",
    ReturnTypeName = ClrNames.Bool,
    ParameterTypeNames = [ClrNames.String, $"{ClrNames.Int64}&"],
    MinimumVersion = "2.46.0", // We introduced the `stat` call in ContainerMetadata.TryGetInode() in 2.46.0
    MaximumVersion = "2.48.*", // From 2.49.0 the `stat` call uses ProcessHelpers.StartWithDoNotTrace(), handled by ProcessHelpersStartWithDoNotTraceIntegration
    IntegrationName = nameof(IntegrationId.DatadogTraceVersionConflict))]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ContainerMetadataTryGetInodeIntegration
{
    internal static CallTargetState OnMethodBegin<TTarget>(ref string? path, ref long result)
    {
        // In 2.46.0-2.48.x, the 2.x tracer shells out to `stat` with a plain Process.Start() during
        // initialization, without setting the "do not trace" flag. In a version conflict scenario
        // (2.x manual + 3.x automatic), the 3.x Process integration traces that call. If the 2.x tracer
        // is already registered as the child tracer (e.g. with runtime metrics enabled), getting its
        // sampling priority for that span re-enters the 2.x tracer initialization recursively.
        // TryGetInode() only runs the `stat` command, so we set the 3.x flag for the duration of the call.
        ProcessHelpers.ForceDoNotTrace(true);
        return CallTargetState.GetDefault();
    }

    internal static CallTargetReturn<bool> OnMethodEnd<TTarget>(bool returnValue, Exception? exception, in CallTargetState state)
    {
        // Always reset this back to false
        ProcessHelpers.ForceDoNotTrace(false);
        return new CallTargetReturn<bool>(returnValue);
    }
}
