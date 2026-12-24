// <copyright file="HttpWebRequest_BeginGetRequestStreamV9_Integration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET6_0_OR_GREATER

#nullable enable

using System;
using System.ComponentModel;
using Datadog.Trace.ClrProfiler.CallTarget;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.Http.WebRequest;

/// <summary>
/// CallTarget integration for HttpWebRequest.BeginGetRequestStream
/// </summary>
[InstrumentMethod(
    AssemblyName = WebRequestCommon.NetCoreAssembly,
    TypeName = WebRequestCommon.HttpWebRequestTypeName,
    MethodName = "BeginGetRequestStream",
    ReturnTypeName = ClrNames.IAsyncResult,
    ParameterTypeNames = [ClrNames.AsyncCallback, ClrNames.Object],
    MinimumVersion = "9",
    MaximumVersion = SupportedVersions.LatestDotNet,
    IntegrationName = WebRequestCommon.IntegrationName)]
[Browsable(false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class HttpWebRequest_BeginGetRequestStreamV9_Integration
{
    internal static CallTargetState OnMethodBegin<TTarget>(TTarget instance, AsyncCallback callback, object state)
        => WebRequestCommon.GetRequestStreamV9_OnMethodBegin(instance);

    internal static CallTargetReturn<IAsyncResult?> OnMethodEnd<TTarget>(TTarget instance, IAsyncResult? returnValue, Exception? exception, in CallTargetState state)
        => WebRequestCommon.GetRequestStreamV9_OnMethodEnd(instance, returnValue, exception, in state);
}
#endif
