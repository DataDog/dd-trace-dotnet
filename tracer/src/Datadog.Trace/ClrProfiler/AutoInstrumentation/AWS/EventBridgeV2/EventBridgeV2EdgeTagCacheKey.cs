// <copyright file="EventBridgeV2EdgeTagCacheKey.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.AWS.EventBridgeV2;

/// <summary>
/// Value-type cache key for EventBridgeV2 produce edge tags. An empty bus name leaves out the exchange tag.
/// </summary>
internal readonly record struct EventBridgeV2EdgeTagCacheKey(string EventBusName, string Topic);
