#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Datadog.Trace.Activity;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry;
using Datadog.Trace.DuckTyping;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using ActivityIdFormat = System.Diagnostics.ActivityIdFormat;
using ActivityListener = System.Diagnostics.ActivityListener;
using ActivitySamplingResult = System.Diagnostics.ActivitySamplingResult;
using ActivitySource = System.Diagnostics.ActivitySource;

namespace Benchmarks.Trace;

/// <summary>
/// TEMPORARY benchmark for the cost of the processor injected by TracerProviderBuilderIntegration.
/// Every operation uses a new Activity (and so a new span) running through the real listener pipeline;
/// the baseline skips only the resource processor.
/// </summary>
[MemoryDiagnoser]
public class ResourceAttributeProcessorBenchmark
{
    private const string SourceName = "ResourceAttributeProcessorBenchmarkSource";
    private const string ServiceName = "bench-svc";
    private const string ServiceVersion = "1.2.3";

    private ActivitySource? _source;
    private ActivityListener? _activityListener;
    private TracerProvider? _tracerProvider;
    private BaseProcessor<Activity>? _processor;
    private Action<Activity>? _onStarted;
    private Action<Activity>? _onStopped;

    [GlobalSetup]
    public void GlobalSetup()
    {
        TracerHelper.SetGlobalTracer();
        _source = new ActivitySource(SourceName);
        _activityListener = new ActivityListener { ShouldListenTo = _ => true, Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData };
        ActivitySource.AddActivityListener(_activityListener);

        ActivityListenerHandler.OnActivitySourceShouldListenTo(_source.DuckCast<IActivitySource>());
        _onStarted = (Action<Activity>)ActivityListenerDelegatesBuilder.CreateOnActivityStartedDelegate(typeof(Activity), ActivityShape.Activity6);
        _onStopped = (Action<Activity>)ActivityListenerDelegatesBuilder.CreateOnActivityStoppedDelegate(typeof(Activity), ActivityShape.Activity6);

        _processor = (BaseProcessor<Activity>)Activator.CreateInstance(GetProcessorType(out var source))!;

        // Building the provider sets the processor's ParentProvider, as it would be in production
        _tracerProvider = Sdk.CreateTracerProviderBuilder()
                             .SetResourceBuilder(
                                  ResourceBuilder.CreateDefault()
                                                 .AddService(ServiceName, serviceVersion: ServiceVersion)
                                                 .AddAttributes(
                                                      new KeyValuePair<string, object>[]
                                                      {
                                                          new("deployment.environment", "bench"),
                                                          new("host.name", "bench-host"),
                                                          new("custom.number", 42),
                                                      }))
                             .AddProcessor(_processor)
                             .Build();

        // Make sure the benchmark exercises the full path, and report which implementation is loaded
        var activity = StartActivity();
        _onStarted(activity);
        _processor.OnStart(activity);
        if (!ActivityHandlerCommon.ActivityMappingById.TryGetValue(ActivityKey.From(activity.DuckCast<IActivity>()), out var mapping))
        {
            throw new InvalidOperationException("The Activity has no span");
        }

        var span = mapping.Scope.Span;
        if (span.ServiceName != ServiceName || span.GetTag("version") != ServiceVersion || span.GetTag("deployment.environment") != "bench")
        {
            throw new InvalidOperationException($"The resource attributes were not applied: service={span.ServiceName}, version={span.GetTag("version")}");
        }

        activity.Stop();
        _onStopped(activity);

        var hasResourceTags = typeof(TracerProviderBuilderIntegration).Assembly.GetType("Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry.ResourceTags") is not null;
        Console.WriteLine($"// APPARATUS: processor type from {source}; ResourceTags type present: {hasResourceTags}");
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _tracerProvider!.Dispose();
        _source!.Dispose();
        _activityListener!.Dispose();
        TracerHelper.CleanupGlobalTracer();
    }

    [Benchmark(Baseline = true)]
    public void StartStop()
    {
        var activity = StartActivity();
        _onStarted!(activity);
        activity.Stop();
        _onStopped!(activity);
    }

    [Benchmark]
    public void StartStop_WithResourceProcessor()
    {
        var activity = StartActivity();
        _onStarted!(activity);
        _processor!.OnStart(activity);
        activity.Stop();
        _onStopped!(activity);
    }

    private static Type GetProcessorType(out string source)
    {
        var integration = typeof(TracerProviderBuilderIntegration);

        // Before: a static field populated by the integration's static constructor
        if (integration.GetField("_cachedProcessorType", BindingFlags.NonPublic | BindingFlags.Static) is { } field)
        {
            source = "_cachedProcessorType";
            return (Type?)field.GetValue(null) ?? throw new InvalidOperationException("The processor type was not created");
        }

        // After: a per-TTarget cache, where TTarget is the type declaring the instrumented Build method
        var cache = integration.GetNestedType("Cache`1", BindingFlags.NonPublic)!.MakeGenericType(typeof(TracerProviderBuilderExtensions));
        source = "Cache<TracerProviderBuilderExtensions>";
        return (Type?)cache.GetField("ProcessorType", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)
            ?? throw new InvalidOperationException("The processor type was not created");
    }

    private Activity StartActivity()
    {
        var activity = _source!.CreateActivity("operation", System.Diagnostics.ActivityKind.Internal)
                    ?? throw new InvalidOperationException("Failed to create an activity");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        return activity;
    }
}
