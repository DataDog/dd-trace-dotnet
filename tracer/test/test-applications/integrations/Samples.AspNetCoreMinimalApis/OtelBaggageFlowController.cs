using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OtelBaggage = OpenTelemetry.Baggage;

namespace Samples.AspNetCoreMinimalApis;

public class OtelBaggageFlowController : ControllerBase
{
    private static readonly PropertyInfo DatadogBaggageCurrent =
        Type.GetType("Datadog.Trace.Baggage, Datadog.Trace", throwOnError: true).GetProperty("Current");

    [HttpGet("/otel-baggage/execution-context")]
    public async Task<IActionResult> ExecutionContext()
    {
        using var scope = SampleHelpers.CreateScope("BaggageFlow");

        // Write through Datadog first to verify the OpenTelemetry getter reads the tracer's baggage.
        var original = GetDatadogBaggage();
        original.Clear();
        original["parent"] = "1";
        RecordBaggage("initial");

        var parent = OtelBaggage.Current;
        OtelBaggage.Current = parent;
        SampleHelpers.TrySetTag(scope, "baggage.same-reference", ReferenceEquals(original, GetDatadogBaggage()).ToString());

        OtelBaggage.SetBaggage("set", "2");
        RecordBaggage("set");
        OtelBaggage.SetBaggage(new Dictionary<string, string> { ["items"] = "3" });
        RecordBaggage("set-items");
        OtelBaggage.RemoveBaggage("set");
        RecordBaggage("remove");

        // An explicitly supplied empty instance must replace Current rather than inherit its items.
        OtelBaggage.SetBaggage("only", "4", OtelBaggage.Create());
        RecordBaggage("explicit-empty");
        OtelBaggage.ClearBaggage();
        RecordBaggage("clear");

        OtelBaggage.Current = parent;
        RecordBaggage("parent");
        await UpdateChildAsync();
        RecordBaggage("after-child-async");

        OtelBaggage.Current = parent;
        RecordBaggage("forked-parent");
        var parentUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = Task.Run(async () =>
        {
            await parentUpdated.Task;
            RecordBaggage("forked-child-before-write");
            OtelBaggage.SetBaggage("forked", "4");
            RecordBaggage("forked-child-after-write");
        });

        OtelBaggage.SetBaggage("after-fork", "3");
        parentUpdated.SetResult();
        await child;
        RecordBaggage("parent-after-forked-child-completes");

        return Ok();

        async Task UpdateChildAsync()
        {
            await Task.Yield();
            OtelBaggage.SetBaggage("child", "2");
            RecordBaggage("child");
        }

        void RecordBaggage(string step)
        {
            SampleHelpers.TrySetTag(scope, $"baggage.{step}.datadog", Format(GetDatadogBaggage()));
            SampleHelpers.TrySetTag(scope, $"baggage.{step}.otel", Format(OtelBaggage.Current.GetBaggage()));
        }
    }

    private static IDictionary<string, string> GetDatadogBaggage() =>
        (IDictionary<string, string>)DatadogBaggageCurrent.GetValue(null);

    private static string Format(IEnumerable<KeyValuePair<string, string>> baggage) =>
        string.Join(",", baggage.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => $"{item.Key}={item.Value}"));
}
