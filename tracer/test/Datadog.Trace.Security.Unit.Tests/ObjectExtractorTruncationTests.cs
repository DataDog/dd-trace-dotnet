// <copyright file="ObjectExtractorTruncationTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
#if NETFRAMEWORK
using System.Runtime.Serialization;
#endif
#if NETCOREAPP3_1_OR_GREATER
using System.Text.Json;
#endif
#if NETCOREAPP
using System.Threading;
using System.Threading.Tasks;
#endif
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Coordinator;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.WafEncoding;
using Datadog.Trace.Security.Unit.Tests.Utils;
using Datadog.Trace.Telemetry;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
#if NETCOREAPP
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Moq;
#endif
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests;

// Sequential, as it replaces the global metrics collector
[Collection(nameof(SecuritySequentialTests))]
public class ObjectExtractorTruncationTests : WafLibraryRequiredTest
{
    [SkippableTheory]
    [CombinatorialData]
    public void GivenAMapLargerThanTheLimit_WhenExtractedAndEncoded_ThenItsOriginalSizeIsRecorded(bool useUnsafeEncoder)
    {
        var body = Enumerable.Range(0, 300).ToDictionary(i => $"key{i}", i => (object)$"value{i}");

        var truncation = ExtractAndEncode(useUnsafeEncoder, body);

        truncation.ContainerSize.Should().Be(300);
        truncation.Reason.Should().Be(MetricTags.TruncationReason.ListOrMapTooLarge);
    }

#if NETCOREAPP3_1_OR_GREATER
    // the body of the system-tests Test_Truncation
    [SkippableTheory]
    [CombinatorialData]
    public void GivenAJsonBodyLargerThanTheLimits_WhenExtractedAndEncoded_ThenEveryTruncationIsRecorded(bool useUnsafeEncoder)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            { "deepObject", MakeNestedMap(25) },
            { "longValue", new string('a', 5000) },
            { "largeObject", Enumerable.Range(0, 300).ToDictionary(i => $"key{i}", i => (object)$"value{i}") },
            { "largeArray", Enumerable.Range(0, 400).ToList() },
        });

        var truncation = ExtractAndEncode(useUnsafeEncoder, JsonSerializer.Deserialize<JsonElement>(json));

        truncation.StringLength.Should().Be(5000);
        truncation.ContainerSize.Should().Be(400);
        truncation.ContainerDepth.Should().BeGreaterThan(0);
    }

    [SkippableTheory]
    [CombinatorialData]
    public void GivenAJsonObjectLargerThanTheLimit_WhenExtractedAndEncoded_ThenItsOriginalSizeIsRecorded(bool useUnsafeEncoder)
    {
        var json = JsonSerializer.Serialize(Enumerable.Range(0, 300).ToDictionary(i => $"key{i}", i => $"value{i}"));

        var truncation = ExtractAndEncode(useUnsafeEncoder, JsonSerializer.Deserialize<JsonElement>(json));

        truncation.ContainerSize.Should().Be(300);
        truncation.Reason.Should().Be(MetricTags.TruncationReason.ListOrMapTooLarge);
    }

    [SkippableTheory]
    [CombinatorialData]
    public void GivenAJsonObjectOverTheLimitWhoseNamesRepeatUnderIt_WhenExtractedAndEncoded_ThenNothingIsRecorded(bool useUnsafeEncoder)
    {
        var json = "{" + string.Join(",", Enumerable.Range(0, 300).Select(i => $"\"key{i % 100}\":{i}")) + "}";

        using var document = JsonDocument.Parse(json);

        var truncation = ExtractAndEncode(useUnsafeEncoder, document.RootElement);

        truncation.Truncated.Should().BeFalse();
    }
#endif

    [SkippableTheory]
    [CombinatorialData]
    public void GivenAListLargerThanTheLimit_WhenExtractedAndEncoded_ThenItsOriginalSizeIsRecorded(bool useUnsafeEncoder)
    {
        var body = new { Items = Enumerable.Range(0, 300).Select(i => $"value{i}").ToList() };

        var truncation = ExtractAndEncode(useUnsafeEncoder, body);

        truncation.ContainerSize.Should().Be(300);
        truncation.Reason.Should().Be(MetricTags.TruncationReason.ListOrMapTooLarge);
    }

    [SkippableTheory]
    [CombinatorialData]
    public void GivenAnObjectDeeperThanTheLimit_WhenExtractedAndEncoded_ThenTheDepthIsRecorded(bool useUnsafeEncoder)
    {
        var truncation = ExtractAndEncode(useUnsafeEncoder, MakeNestedMap(25));

        truncation.ContainerDepth.Should().BeGreaterThan(0);
        truncation.Reason.Should().Be(MetricTags.TruncationReason.ObjectTooDeep);
    }

    [SkippableTheory]
    [CombinatorialData]
    public void GivenContainersAtTheLimit_WhenExtractedAndEncoded_ThenNothingIsRecorded(bool useUnsafeEncoder)
    {
        var body = new
        {
            Map = Enumerable.Range(0, WafConstants.MaxContainerSize).ToDictionary(i => $"key{i}", i => (object)$"value{i}"),
            List = Enumerable.Range(0, WafConstants.MaxContainerSize).Select(i => $"value{i}").ToList(),
        };

        var truncation = ExtractAndEncode(useUnsafeEncoder, body);

        truncation.Truncated.Should().BeFalse();
    }

    [SkippableTheory]
    [CombinatorialData]
    public void GivenAMapLargerThanTheLimitWhoseKeysCollapseUnderIt_WhenExtractedAndEncoded_ThenNothingIsRecorded(bool useUnsafeEncoder, bool generic)
    {
        // over the limit, but half the keys go when converted to strings: the non-generic map merges 1 and "1", the generic one drops the null keys
        object body = generic
                          ? Enumerable.Range(0, 300).ToDictionary(i => new NullNamedKey(i % 2 == 0 ? $"key{i}" : null), i => (object)$"value{i}")
                          : new Hashtable(Enumerable.Range(0, 150).SelectMany(i => new object[] { i, i.ToString() }).ToDictionary(k => k, k => (object)"value"));

        var truncation = ExtractAndEncode(useUnsafeEncoder, body);

        truncation.Truncated.Should().BeFalse();
    }

    [Fact]
    public void GivenACollectionWithGenericViewsOfDifferentCounts_WhenExtracted_ThenItsCountIsTreatedAsUnknown()
    {
        var extracted = ObjectExtractor.Extract(new TwoViewCollection());

        extracted.Should().BeAssignableTo<ICollection<object?>>().Which.Should().HaveCount(WafConstants.MaxContainerSize);
        extracted.Should().BeAssignableTo<ITruncatedContainer>().Which.OriginalCount.Should().Be(WafConstants.MaxContainerSize + 1);
    }

#if NETCOREAPP3_1_OR_GREATER
    [Fact]
    public void GivenACollectionOfACollectibleType_WhenExtracted_ThenTheTypeCanBeUnloaded()
    {
        var collectibleType = ExtractEmptySetOfACollectibleType();

        for (var i = 0; i < 10 && collectibleType.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        collectibleType.IsAlive.Should().BeFalse();
    }
#endif

    [Fact]
    public void GivenASetThatOnlyExposesAGenericCount_WhenExtracted_ThenItsExactSizeIsKept()
    {
        var extracted = ObjectExtractor.Extract(new HashSet<int>(Enumerable.Range(0, 300)));

        extracted.Should().BeAssignableTo<ICollection<object?>>().Which.Should().HaveCount(WafConstants.MaxContainerSize);
        extracted.Should().BeAssignableTo<ITruncatedContainer>().Which.OriginalCount.Should().Be(300);
    }

    [Theory]
    [CombinatorialData]
    public void GivenASourceWhoseDiscardedElementsThrowWhenRead_WhenExtracted_ThenTheyAreNotRead(bool exposesCount)
    {
        var source = exposesCount ? new ThrowingPastTheLimitCollection() : new ThrowingPastTheLimitEnumerable();

        var extracted = ObjectExtractor.Extract(source);

        extracted.Should().BeAssignableTo<ICollection<object?>>().Which.Should().HaveCount(WafConstants.MaxContainerSize);
        extracted.Should().BeAssignableTo<ITruncatedContainer>()
                 .Which.OriginalCount.Should().Be(exposesCount ? ThrowingPastTheLimitEnumerable.Size : WafConstants.MaxContainerSize + 1);
    }

#if NETFRAMEWORK
    [Theory]
    [CombinatorialData]
    public void GivenADataContractWithMoreMembersThanTheLimit_WhenExtracted_ThenOnlyTheEmittedMembersCount(bool lastMemberEmitted)
    {
        // the last member is [DataMember(EmitDefaultValue = false)], so the serializer omits it when it's null
        var fields = CreateDataContractType(WafConstants.MaxContainerSize + 1).GetFields();
        var instance = Activator.CreateInstance(fields[0].DeclaringType!);
        for (var i = 0; i < fields.Length - 1; i++)
        {
            fields[i].SetValue(instance, "value");
        }

        fields[fields.Length - 1].SetValue(instance, lastMemberEmitted ? "value" : null);

        var extracted = ObjectExtractor.ExtractDataContract(instance);

        extracted.Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Which.Should().HaveCount(WafConstants.MaxContainerSize);
        if (lastMemberEmitted)
        {
            extracted.Should().BeAssignableTo<ITruncatedContainer>().Which.OriginalCount.Should().Be(WafConstants.MaxContainerSize + 1);
        }
        else
        {
            extracted.Should().NotBeAssignableTo<ITruncatedContainer>();
        }
    }

    private static Type CreateDataContractType(int memberCount)
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ObjectExtractorTruncationTests.DataContracts"), AssemblyBuilderAccess.Run)
                                    .DefineDynamicModule("DataContracts");
        var type = module.DefineType("WideDataContract" + memberCount, TypeAttributes.Public | TypeAttributes.Class);
        type.SetCustomAttribute(new CustomAttributeBuilder(typeof(DataContractAttribute).GetConstructor(Type.EmptyTypes)!, []));

        var dataMember = typeof(DataMemberAttribute).GetConstructor(Type.EmptyTypes)!;
        var emitDefaultValue = typeof(DataMemberAttribute).GetProperty(nameof(DataMemberAttribute.EmitDefaultValue))!;
        for (var i = 0; i < memberCount; i++)
        {
            var field = type.DefineField($"Member{i}", typeof(string), FieldAttributes.Public);
            field.SetCustomAttribute(
                i == memberCount - 1
                    ? new CustomAttributeBuilder(dataMember, [], [emitDefaultValue], [false])
                    : new CustomAttributeBuilder(dataMember, []));
        }

        return type.CreateType()!;
    }
#endif

#if NETCOREAPP
    [SkippableFact]
    public void GivenARequestBodyLargerThanTheLimits_WhenChecked_ThenTheTruncationIsSetOnTheWebSpan()
    {
        var body = new
        {
            LargeObject = Enumerable.Range(0, 300).ToDictionary(i => $"key{i}", i => (object)$"value{i}"),
            DeepObject = MakeNestedMap(25),
        };

        var span = CheckBodyAndCloseWebSpan(body, NullMetricsTelemetryCollector.Instance);

        span.GetMetric(Metrics.AppSecTruncatedContainerSize).Should().Be(300);
        span.GetMetric(Metrics.AppSecTruncatedContainerDepth).Should().BeGreaterThan(0);
    }

    [SkippableFact]
    public async Task GivenARequestBodyOnlyLargerThanTheSizeLimit_WhenTheRequestEnds_ThenTheTruncationIsReportedInTheTelemetry()
    {
        var body = new { LargeObject = Enumerable.Range(0, 300).ToDictionary(i => $"key{i}", i => (object)$"value{i}") };
        var collector = new MetricsTelemetryCollector(Timeout.InfiniteTimeSpan);

        CheckBodyAndCloseWebSpan(body, collector);

        await collector.DisposeAsync();
        var metrics = collector.GetMetrics().Metrics ?? [];
        metrics.Should().ContainSingle(m => m.Metric == "waf.input_truncated")
               .Which.Tags.Should().Contain("truncation_reason:2");
        metrics.Should().ContainSingle(m => m.Metric == "waf.requests")
               .Which.Tags.Should().Contain("input_truncated:true");
    }
#endif

    private static Dictionary<string, object> MakeNestedMap(int nestingDepth)
    {
        var root = new Dictionary<string, object> { { "value", "a" } };
        for (var i = 0; i < nestingDepth; i++)
        {
            root = new Dictionary<string, object> { { "a", root } };
        }

        return root;
    }

#if NETCOREAPP3_1_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExtractEmptySetOfACollectibleType()
    {
        var type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ObjectExtractorTruncationTests.Collectible"), AssemblyBuilderAccess.RunAndCollect)
                                  .DefineDynamicModule("Collectible")
                                  .DefineType("PluginType", TypeAttributes.Public | TypeAttributes.Class)
                                  .CreateType()!;
        ObjectExtractor.Extract(Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(type)));
        return new WeakReference(type);
    }
#endif

    private static TruncationInfo ExtractAndEncode(bool useUnsafeEncoder, object body)
    {
        IEncoder encoder = useUnsafeEncoder ? new Encoder() : new EncoderLegacy(WafLibraryInvoker!);
        var extracted = ObjectExtractor.Extract(body);
        extracted.Should().NotBeNull();

        using var result = encoder.Encode(new Dictionary<string, object> { { AddressesConstants.RequestBody, extracted! } }, applySafetyLimits: true);
        return result.Truncation;
    }

#if NETCOREAPP
    // the WAF run records waf.input_truncated in the global collector and closing the web span records waf.requests
    private Span CheckBodyAndCloseWebSpan(object body, IMetricsTelemetryCollector metrics)
    {
        var httpContext = new Mock<HttpContext>();
        var httpResponse = new Mock<HttpResponse>();
        httpResponse.Setup(x => x.StatusCode).Returns(200);
        httpContext.Setup(x => x.Response).Returns(httpResponse.Object);
        var routing = new Mock<IRoutingFeature>();
        routing.Setup(x => x.RouteData).Returns(new RouteData());
        httpContext.Setup(x => x.Features[typeof(IRoutingFeature)]).Returns(routing.Object);
        var traceContext = new TraceContext(new EmptyDatadogTracer());
        var span = new Span(new SpanContext(parent: null, traceContext, serviceName: "My Service Name", traceId: (TraceId)100, spanId: 200), DateTimeOffset.Now);
        using var security = new AppSec.Security(waf: CreateWaf().Waf);
        var previousMetrics = TelemetryFactory.SetMetricsForTesting(metrics);

        try
        {
            security.CheckBody(httpContext.Object, span, body, response: false);
            traceContext.AppSecRequestContext.CloseWebSpan(span, metrics);
        }
        finally
        {
            TelemetryFactory.SetMetricsForTesting(previousMetrics);
            traceContext.AppSecRequestContext.DisposeAdditiveContext();
        }

        return span;
    }
#endif

    // A source larger than the limit whose elements past the limit throw when read
    private class ThrowingPastTheLimitEnumerable : IEnumerable<string>
    {
        public const int Size = 300;

        public IEnumerator<string> GetEnumerator() => new Enumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Enumerator : IEnumerator<string>
        {
            private int _index = -1;

            public string Current => _index < WafConstants.MaxContainerSize ? $"value{_index}" : throw new InvalidOperationException("Read past the limit");

            object IEnumerator.Current => Current;

            public bool MoveNext() => ++_index < Size;

            public void Reset() => _index = -1;

            public void Dispose()
            {
            }
        }
    }

    private sealed class ThrowingPastTheLimitCollection : ThrowingPastTheLimitEnumerable, IReadOnlyCollection<string>
    {
        public int Count => Size;
    }

    // Its non-generic enumeration walks the int view, over the limit, while its string view has a single item
    private sealed class TwoViewCollection : IReadOnlyCollection<string>, IReadOnlyCollection<int>
    {
        int IReadOnlyCollection<string>.Count => 1;

        int IReadOnlyCollection<int>.Count => 300;

        IEnumerator<string> IEnumerable<string>.GetEnumerator() => new List<string> { "value" }.GetEnumerator();

        IEnumerator<int> IEnumerable<int>.GetEnumerator() => Enumerable.Range(0, 300).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<int>)this).GetEnumerator();
    }

    private sealed class NullNamedKey(string? name)
    {
        public override string? ToString() => name;
    }
}
