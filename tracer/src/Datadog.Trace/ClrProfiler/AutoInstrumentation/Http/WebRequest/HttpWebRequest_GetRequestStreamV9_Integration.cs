// <copyright file="HttpWebRequest_GetRequestStreamV9_Integration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER
#nullable enable

using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.WebRequest;

/// <summary>
/// CallTarget integration for HttpWebRequest.GetRequestStream
/// </summary>
[InstrumentMethod(
    AssemblyName = WebRequestCommon.NetCoreAssembly,
    TypeName = WebRequestCommon.HttpWebRequestTypeName,
    MethodName = "GetRequestStream",
    ReturnTypeName = ClrNames.Stream,
    MinimumVersion = "9",
    MaximumVersion = SupportedVersions.LatestDotNet,
    IntegrationName = WebRequestCommon.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class HttpWebRequest_GetRequestStreamV9_Integration
{
    internal static CallTargetState OnMethodBegin<TTarget>(TTarget instance)
        => WebRequestCommon.GetRequestStreamV9_OnMethodBegin(instance);
}
#endif
