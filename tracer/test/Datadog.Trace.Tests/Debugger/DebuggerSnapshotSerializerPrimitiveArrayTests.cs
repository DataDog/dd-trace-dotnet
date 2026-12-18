// <copyright file="DebuggerSnapshotSerializerPrimitiveArrayTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger;

/// <summary>
/// Serializes the same input with the primitive array fast path on and off and expects identical JSON and incomplete reasons.
/// In the redaction collection because one test sets redacted types on the shared <see cref="Redaction"/> instance.
/// </summary>
[Collection(nameof(RedactionTests))]
public class DebuggerSnapshotSerializerPrimitiveArrayTests : IDisposable
{
    public DebuggerSnapshotSerializerPrimitiveArrayTests()
    {
        Redaction.Instance.ResetInstance();
    }

    public enum ElementFailure
    {
        Throw,
        ThrowCanceled,
        TimeOut,
    }

    public static TheoryData<string, Array> PrimitiveArrays() => new()
    {
        { "bool", new[] { true, false, true } },
        { "char", new[] { '\0', 'a', '"', '\\', '\n', '\t', '\u007f', '\uD83D', '\uDE00', '￿' } },
        { "byte", new byte[] { byte.MinValue, 1, 127, 128, byte.MaxValue } },
        { "sbyte", new sbyte[] { sbyte.MinValue, -1, 0, sbyte.MaxValue } },
        { "short", new short[] { short.MinValue, -1, 0, short.MaxValue } },
        { "ushort", new ushort[] { ushort.MinValue, 1, ushort.MaxValue } },
        { "int", new[] { int.MinValue, -1, 0, 42, int.MaxValue } },
        { "uint", new[] { uint.MinValue, 1u, uint.MaxValue } },
        { "long", new[] { long.MinValue, -1L, 0L, long.MaxValue } },
        { "ulong", new[] { ulong.MinValue, 1UL, ulong.MaxValue } },
        { "float", new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.MinValue, float.MaxValue, float.Epsilon, -0f, 0.1f, 1f / 3 } },
        { "double", new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.MinValue, double.MaxValue, double.Epsilon, -0d, 0.1, 1d / 3 } },
        { "decimal", new[] { decimal.MinValue, decimal.MaxValue, 0.1m, -1.50m, decimal.Zero } },
        { "IntPtr", new[] { IntPtr.Zero, new IntPtr(-1), new IntPtr(int.MinValue), new IntPtr(int.MaxValue) } },
        { "UIntPtr", new[] { UIntPtr.Zero, new UIntPtr(1), new UIntPtr(uint.MaxValue) } },
    };

    // Shapes that keep the generic path, and primitive arrays reached below the top level.
    public static TheoryData<string, object, Type> OtherShapes() => new()
    {
        { "uint[] declared as int[]", new[] { uint.MaxValue, 1u }, typeof(int[]) },
        { "int[] declared as object", new[] { 1, 2 }, typeof(object) },
        { "enum[]", new[] { DayOfWeek.Monday, (DayOfWeek)42 }, typeof(DayOfWeek[]) },
        { "int?[]", new int?[] { 1, null }, typeof(int?[]) },
        { "int[,]", CreateMatrix(), typeof(int[,]) },
        { "int[] with lower bound 1", Array.CreateInstance(typeof(int), [2], [1]), typeof(Array) },
        { "object[] of boxed ints", new object[] { 1, 2L, 3.5 }, typeof(object[]) },
        { "string[]", new[] { "a", "b" }, typeof(string[]) },
        { "List<int>", new List<int> { 1, 2 }, typeof(List<int>) },
        { "int[] in object[]", new object[] { new[] { 1, 2 }, new[] { 0.5 } }, typeof(object[]) },
        { "int[] in List<int[]>", new List<int[]> { new[] { 1 }, Array.Empty<int>() }, typeof(List<int[]>) },
        { "int[] field", new ArrayHolder(), typeof(ArrayHolder) },
    };

    public void Dispose()
    {
        Redaction.Instance.ResetInstance();
    }

    [Theory]
    [MemberData(nameof(PrimitiveArrays))]
    public void PrimitiveArray_WritesSameJsonAsGenericPath(string description, Array array)
    {
        var elementType = array.GetType().GetElementType() ?? throw new ArgumentException("Not an array type", nameof(array));
        foreach (var value in new[] { array, Array.CreateInstance(elementType, 0) })
        {
            foreach (var limits in LimitVariants(value.Length))
            {
                AssertSameAsGenericPath(value, value.GetType(), limits, $"{description}[{value.Length}] with {limits}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(PrimitiveArrays))]
    public void PrimitiveArray_InOtherCulture_WritesSameJsonAsGenericPath(string description, Array array)
    {
        AssertSameAsGenericPath(array, array.GetType(), Limits(), description, before: static _ => CultureInfo.CurrentCulture = new CultureInfo("fr-FR"));
    }

    [Theory]
    [InlineData(ElementFailure.Throw)]
    [InlineData(ElementFailure.ThrowCanceled)]
    public void ElementFailure_WritesSameJsonAsGenericPath(ElementFailure failure)
    {
        int[] array = [-1, -2, -3];
        for (var element = 1; element <= array.Length; element++)
        {
            foreach (var maxCollectionSize in new[] { 2, 100 })
            {
                var failingElement = element;
                var json = AssertSameAsGenericPath(
                    array,
                    array.GetType(),
                    Limits(maxCollectionSize: maxCollectionSize),
                    $"{failure} at element {failingElement}, max {maxCollectionSize}",
                    before: budget => CultureInfo.CurrentCulture = new FailingNumberFormatCulture(failingElement, failure, budget));

                // Proves the failure happened: that element isn't written.
                json.Should().NotContain($"\"value\":\"-{failingElement}\"");
            }
        }
    }

    [Fact]
    public void TimeOut_StopsAtSameElementAsGenericPath()
    {
        // The fast path reads the clock only every few elements: a budget used up while formatting the last element
        // before a clock read stops both paths after that element.
        const int lastWritten = DebuggerSnapshotSerializer.ElementsPerClockRead;
        var array = Enumerable.Range(1, lastWritten + 4).Select(i => -i).ToArray();

        var json = AssertSameAsGenericPath(
            array,
            array.GetType(),
            Limits(),
            $"timeout at element {lastWritten}",
            before: static budget => CultureInfo.CurrentCulture = new FailingNumberFormatCulture(lastWritten, ElementFailure.TimeOut, budget));

        json.Should().EndWith($$$"""{"type":"Int32","value":"-{{{lastWritten}}}"}],"notCapturedReason":"timeout"}}""");
    }

    [Theory]
    [MemberData(nameof(OtherShapes))]
    public void OtherShapes_WriteSameJsonAsGenericPath(string description, object value, Type declaredType)
    {
        AssertSameAsGenericPath(value, declaredType, Limits(), description);
    }

    [Fact]
    public void RedactedElementType_WritesSameJsonAsGenericPath()
    {
        Redaction.Instance.SetConfig([], [], ["System.Int32"]);
        int[] array = [1, 2];

        var json = AssertSameAsGenericPath(array, array.GetType(), Limits(), "redacted System.Int32");

        json.Should().Contain("\"notCapturedReason\":\"redactedType\"");
        json.Should().NotContain("\"value\"");
    }

    [Fact]
    public void LongArray_OverMaxLength_WritesTruncatedValues()
    {
        long[] array = [12345, 1];

        var (json, incompleteReasons) = Serialize(array, array.GetType(), Limits(maxLength: 3), fastPathDisabled: false);

        json.Should().Be("""{"arg":{"type":"Int64[]","size":2,"elements":[{"type":"Int64","value":"123","truncated":true},{"type":"Int64","value":"1"}]}}""");
        (incompleteReasons & (1u << (int)MetricTags.DebuggerCaptureIncompleteReason.StringLength)).Should().NotBe(0);
    }

    // A budget that doesn't run out during a test, so results don't depend on machine speed.
    internal static StrongBox<SerializationBudget> CreateTestBudget()
        => new(SerializationBudget.Create(int.MaxValue, isDebuggerAttached: false));

    internal static (string Json, uint IncompleteReasons) Serialize(
        object? value,
        Type declaredType,
        CaptureLimitInfo limits,
        bool fastPathDisabled,
        Action<StrongBox<SerializationBudget>>? before = null,
        StrongBox<SerializationBudget>? budget = null)
    {
        budget ??= CreateTestBudget();
        using var stringWriter = new StringWriter(CultureInfo.InvariantCulture);
        using var jsonWriter = new JsonTextWriter(stringWriter);
        uint incompleteReasons = 0;

        var previousCulture = CultureInfo.CurrentCulture;
        DebuggerSnapshotSerializer.PrimitiveArrayFastPathDisabled = fastPathDisabled;
        try
        {
            // Runs per path, so a culture that counts lookups starts from zero on both; finally restores the culture.
            before?.Invoke(budget);

            jsonWriter.WriteStartObject();
            DebuggerSnapshotSerializer.Serialize(value, declaredType, "arg", jsonWriter, limits, ref budget.Value, ref incompleteReasons);
            jsonWriter.WriteEndObject();
        }
        finally
        {
            DebuggerSnapshotSerializer.PrimitiveArrayFastPathDisabled = false;
            CultureInfo.CurrentCulture = previousCulture;
        }

        jsonWriter.Flush();
        return (stringWriter.ToString(), incompleteReasons);
    }

    private static string AssertSameAsGenericPath(
        object value,
        Type declaredType,
        CaptureLimitInfo limits,
        string because,
        Action<StrongBox<SerializationBudget>>? before = null)
    {
        var generic = Serialize(value, declaredType, limits, fastPathDisabled: true, before);
        var fast = Serialize(value, declaredType, limits, fastPathDisabled: false, before);

        fast.Json.Should().Be(generic.Json, because);
        fast.IncompleteReasons.Should().Be(generic.IncompleteReasons, because);
        return fast.Json;
    }

    private static IEnumerable<CaptureLimitInfo> LimitVariants(int length)
    {
        var collectionSizes = new HashSet<int> { 0, 1, Math.Max(0, length - 1), length, length + 1, 100 };
        foreach (var maxCollectionSize in collectionSizes)
        {
            foreach (var maxLength in new[] { 0, 1, 3, 255 })
            {
                yield return Limits(maxCollectionSize: maxCollectionSize, maxLength: maxLength);
            }
        }
    }

    private static CaptureLimitInfo Limits(int maxCollectionSize = 100, int maxLength = 255)
        => new(MaxReferenceDepth: 3, MaxCollectionSize: maxCollectionSize, MaxLength: maxLength, MaxFieldCount: 20);

    private static int[,] CreateMatrix()
    {
        var matrix = new int[2, 2];
        matrix[0, 1] = 1;
        matrix[1, 0] = -1;
        return matrix;
    }

    // Formatting a negative int asks a CultureInfo subclass for its NumberFormatInfo once, on every runtime,
    // so failing the Nth lookup fails the Nth element's ToString().
    internal sealed class FailingNumberFormatCulture(int failingLookup, ElementFailure failure, StrongBox<SerializationBudget> budget) : CultureInfo("en-US")
    {
        private int _lookups;

        public override object? GetFormat(Type? formatType)
        {
            if (formatType == typeof(NumberFormatInfo) && ++_lookups == failingLookup)
            {
                switch (failure)
                {
                    case ElementFailure.Throw:
                        throw new InvalidOperationException("GetFormat failed");
                    case ElementFailure.ThrowCanceled:
                        throw new OperationCanceledException("GetFormat canceled");
                    default:
                        budget.Value.Expire();
                        break;
                }
            }

            return base.GetFormat(formatType);
        }
    }

#pragma warning disable CS0414
    private sealed class ArrayHolder
    {
        private int[] _ints = [3, 4];
        private double[] _doubles = [double.NaN];
    }
#pragma warning restore CS0414
}
