// <copyright file="ResourceTags.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;

/// <summary>
/// The span tags derived from an OpenTelemetry <c>TracerProvider</c>'s Resource. The Resource can't change once the
/// provider is built, so these are computed once per processor instead of on every Activity start.
/// </summary>
internal sealed class ResourceTags
{
    internal static readonly ResourceTags Empty = new([]);

    private readonly Entry[] _entries;

    private ResourceTags(Entry[] entries)
    {
        _entries = entries;
    }

    private enum Kind
    {
        Tag,
        ServiceName,
        UnknownServiceName,
        ServiceVersion,
    }

    /// <summary>
    /// Reads the Resource of the provider that owns <paramref name="processor"/>.
    /// </summary>
    /// <returns>The tags to apply, or <see cref="Empty"/> if the Resource can't be read.</returns>
    public static ResourceTags Create(object processor)
    {
        // OpenTelemetry sets ParentProvider before the provider starts listening for Activities, so it's safe to
        // permanently cache Empty if it's not set
        if (!processor.TryDuckCast<BaseProcessorStruct>(out var baseProcessor)
         || baseProcessor.ParentProvider is not { } parentProvider)
        {
            return Empty;
        }

        // This only runs once per provider, so a one-off reflection call is cheaper overall than emitting and
        // JIT-compiling a DynamicMethod or a duck-typed proxy for ProviderExtensions, neither of which we'd reuse
        if (GetGetResourceMethod(parentProvider)?.Invoke(null, [parentProvider]) is not { } resourceObject
         || !resourceObject.TryDuckCast<IResource>(out var resource))
        {
            return Empty;
        }

        var entries = new List<Entry>();
        foreach (var attribute in resource.Attributes)
        {
            var value = attribute.Value?.ToString();
            var kind = attribute.Value is null
                           ? Kind.Tag
                           : attribute.Key switch
                           {
                               "service.name" when IsUnknownServiceName(value) => Kind.UnknownServiceName,
                               "service.name" => Kind.ServiceName,
                               "service.version" => Kind.ServiceVersion,
                               _ => Kind.Tag,
                           };

            entries.Add(new Entry(attribute.Key, value, kind));
        }

        return new ResourceTags([.. entries]);
    }

    public void ApplyTo(Span span)
    {
        foreach (var entry in _entries)
        {
            // In addition to copying the attribute as a tag, update span fields for specific keys
            switch (entry.Kind)
            {
                case Kind.ServiceName:
                    span.SetTag(entry.Key, entry.Value);
                    span.SetService(entry.Value, null);
                    break;
                case Kind.UnknownServiceName:
                    // Resolved on each call rather than cached, as the tracer settings can change
                    var defaultServiceName = span.Context.TraceContext.CurrentTraceSettings.Settings.DefaultServiceName;
                    span.SetTag(entry.Key, defaultServiceName);
                    span.SetService(defaultServiceName, null);
                    break;
                case Kind.ServiceVersion:
                    span.SetTag(entry.Key, entry.Value);
                    span.SetTag(Tags.Version, entry.Value);
                    break;
                default:
                    span.SetTag(entry.Key, entry.Value);
                    break;
            }
        }
    }

    // if OTEL_SERVICE_NAME isn't set, OpenTelemetry will set "service.name" to:
    // "unknown_service" or "unknown_service:ProcessName"
    private static bool IsUnknownServiceName(string? serviceName)
        => StringUtil.IsNullOrEmpty(serviceName)
        || string.Equals(serviceName, "unknown_service", StringComparison.Ordinal)
        || serviceName.StartsWith("unknown_service:", StringComparison.Ordinal);

    /// <summary>
    /// Gets the public <c>OpenTelemetry.ProviderExtensions.GetResource(this BaseProvider)</c> extension method from the
    /// provider's own assembly, so we use the same OpenTelemetry assemblies as the provider.
    /// </summary>
    private static MethodInfo? GetGetResourceMethod(object provider)
    {
        // ProviderExtensions is defined in the OpenTelemetry assembly, alongside TracerProviderSdk
        var providerExtensionsType = provider.GetType().Assembly.GetType("OpenTelemetry.ProviderExtensions", throwOnError: false);
        if (providerExtensionsType is null)
        {
            return null;
        }

        // Match on the method's own parameter type, which also guarantees the provider can be passed to it
        foreach (var method in providerExtensionsType.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name == "GetResource"
             && method.GetParameters() is { Length: 1 } parameters
             && parameters[0].ParameterType.IsInstanceOfType(provider))
            {
                return method;
            }
        }

        return null;
    }

    private readonly struct Entry(string key, string? value, Kind kind)
    {
        public readonly string Key = key;
        public readonly string? Value = value;
        public readonly Kind Kind = kind;
    }
}
