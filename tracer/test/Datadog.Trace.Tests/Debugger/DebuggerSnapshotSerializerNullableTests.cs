// <copyright file="DebuggerSnapshotSerializerNullableTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Telemetry.Metrics;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Debugger;

public class DebuggerSnapshotSerializerNullableTests
{
    [Fact]
    public void Capture_NonNullNullableStructArgument_CapturesStructFields()
    {
        Point? point = new Point(7, 9);

        var (snapshot, incompleteReasons) = Capture(point, typeof(Point?));

        snapshot.Should().Contain("\"type\":\"Point\"");
        snapshot.Should().Contain("\"X\":{\"type\":\"Int32\",\"value\":\"7\"}");
        snapshot.Should().Contain("\"Y\":{\"type\":\"Int32\",\"value\":\"9\"}");
        snapshot.Should().NotContain("hasValue");
        HasRuntimeError(incompleteReasons).Should().BeFalse();
    }

    [Fact]
    public void Capture_NonNullNullableStructField_CapturesStructFields()
    {
        var holder = new PointHolder { Point = new Point(7, 9) };

        var (snapshot, incompleteReasons) = Capture(holder, typeof(PointHolder));

        snapshot.Should().Contain("\"X\":{\"type\":\"Int32\",\"value\":\"7\"}");
        snapshot.Should().Contain("\"Y\":{\"type\":\"Int32\",\"value\":\"9\"}");
        snapshot.Should().NotContain("hasValue");
        HasRuntimeError(incompleteReasons).Should().BeFalse();
    }

    [Fact]
    public void Capture_NullNullableStructArgument_CapturesIsNull()
    {
        var (snapshot, incompleteReasons) = Capture(null, typeof(Point?));

        snapshot.Should().Contain("\"isNull\":\"true\"");
        HasRuntimeError(incompleteReasons).Should().BeFalse();
    }

    [Fact]
    public void Capture_NonNullNullableStructWithSensitiveField_RedactsField()
    {
        Credentials? credentials = new Credentials("hunter2");

        var (snapshot, incompleteReasons) = Capture(credentials, typeof(Credentials?));

        snapshot.Should().Contain("\"Password\":{\"type\":\"String\",\"notCapturedReason\":\"redactedIdent\"}");
        snapshot.Should().NotContain("hunter2");
        HasRuntimeError(incompleteReasons).Should().BeFalse();
    }

    [Fact]
    public void Capture_NonNullNullableCompilerGeneratedStructField_CapturesStructFields()
    {
        // A compiler-generated struct is walked when it's the declared type, and a T? member declares T.
        var structType = CreateCompilerGeneratedStruct();
        var value = Activator.CreateInstance(structType)!;
        structType.GetField("X")!.SetValue(value, 7);
        var holderType = typeof(NullableHolder<>).MakeGenericType(structType);
        var holder = Activator.CreateInstance(holderType)!;
        holderType.GetProperty("Value")!.SetValue(holder, value);

        var (snapshot, incompleteReasons) = Capture(holder, holderType);

        snapshot.Should().Contain("\"X\":{\"type\":\"Int32\",\"value\":\"7\"}");
        snapshot.Should().NotContain("hasValue");
        HasRuntimeError(incompleteReasons).Should().BeFalse();
    }

    private static (string Snapshot, uint IncompleteReasons) Capture(object? value, Type declaredType)
    {
        // A token that never times out on its own, so the result doesn't depend on machine speed.
        using var cts = new CancellationTokenSource();
        using var stringWriter = new StringWriter(CultureInfo.InvariantCulture);
        using var jsonWriter = new JsonTextWriter(stringWriter);
        uint incompleteReasons = 0;

        jsonWriter.WriteStartObject();
        DebuggerSnapshotSerializer.Serialize(
            value,
            declaredType,
            "arg",
            jsonWriter,
            new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 100, MaxLength: 255, MaxFieldCount: 20),
            cts,
            ref incompleteReasons);
        jsonWriter.WriteEndObject();
        jsonWriter.Flush();

        return (stringWriter.ToString(), incompleteReasons);
    }

    private static Type CreateCompilerGeneratedStruct()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CompilerGeneratedStruct"), AssemblyBuilderAccess.Run);
        var typeBuilder = assembly.DefineDynamicModule("Main").DefineType("<>c__DisplayClass0_0", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout, typeof(ValueType));
        typeBuilder.DefineField("X", typeof(int), FieldAttributes.Public);
        return typeBuilder.CreateTypeInfo()!;
    }

    private static bool HasRuntimeError(uint incompleteReasons)
        => (incompleteReasons & (1u << (int)MetricTags.DebuggerCaptureIncompleteReason.RuntimeError)) != 0;

    private readonly struct Point
    {
        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }

        public int X { get; }

        public int Y { get; }
    }

    private readonly struct Credentials
    {
        public Credentials(string password) => Password = password;

        public string Password { get; }
    }

    private sealed class PointHolder
    {
        public Point? Point { get; set; }
    }

    private sealed class NullableHolder<T>
        where T : struct
    {
        public T? Value { get; set; }
    }
}
