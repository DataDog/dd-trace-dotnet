// <copyright file="RcmClientTarget.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Datadog.Trace.Configuration;
using Datadog.Trace.Processors;

namespace Datadog.Trace.RemoteConfigurationManagement.Protocol;

internal readonly record struct RcmClientTarget(string? Service, string? Env, string? AppVersion, IReadOnlyCollection<string>? ProcessTags)
{
    internal static RcmClientTarget FromSettings(MutableSettings settings)
    {
        var target = ReadSettings(settings);
        // The Agent matches the normalized service and environment.
        return target with
        {
            Service = TraceUtil.NormalizeTag(target.Service),
            Env = TraceUtil.NormalizeTag(target.Env),
            ProcessTags = ReadProcessTags(settings),
        };
    }

    internal static bool HaveSameAssignment(MutableSettings previous, MutableSettings updated)
    {
        var before = ReadSettings(previous);
        var after = ReadSettings(updated);
        if ((before.AppVersion ?? string.Empty) != (after.AppVersion ?? string.Empty)
            || !HaveSameTag(before.Service, after.Service)
            || !HaveSameTag(before.Env, after.Env))
        {
            return false;
        }

        if (ReferenceEquals(previous.ProcessTags, updated.ProcessTags))
        {
            return true;
        }

        IReadOnlyCollection<string>? beforeTags = ReadProcessTags(previous);
        IReadOnlyCollection<string>? afterTags = ReadProcessTags(updated);
        return (beforeTags ?? Array.Empty<string>()).SequenceEqual(afterTags ?? Array.Empty<string>());
    }

    internal RcmClientTarget WithNativeDefaults()
        => new(Service ?? string.Empty, Env ?? string.Empty, AppVersion ?? string.Empty, ProcessTags ?? Array.Empty<string>());

    private static RcmClientTarget ReadSettings(MutableSettings settings)
        => new(settings.DefaultServiceName, settings.Environment, settings.ServiceVersion, null);

    private static List<string>? ReadProcessTags(MutableSettings settings) => settings.ProcessTags?.TagsList;

    private static bool HaveSameTag(string? previous, string? updated)
        => previous == updated || (TraceUtil.NormalizeTag(previous) ?? string.Empty) == (TraceUtil.NormalizeTag(updated) ?? string.Empty);
}
