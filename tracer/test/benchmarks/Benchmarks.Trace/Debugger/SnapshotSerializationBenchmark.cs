// <copyright file="SnapshotSerializationBenchmark.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;

namespace Benchmarks.Trace.Debugger;

/// <summary>
/// Serializes the captures of a method probe snapshot, without the stack and the snapshot metadata.
/// Local only: not part of the CI benchmark list.
/// </summary>
[MemoryDiagnoser]
public class SnapshotSerializationBenchmark
{
    private CaptureLimitInfo _limits;
    private Order? _order;
    private List<int>? _numbers;
    private Dictionary<string, int>? _counts;
    private int[]? _values;
    private List<int>? _items;
    private WideObject? _wide;

    [GlobalSetup]
    public void GlobalSetup()
    {
        TracerHelper.SetGlobalTracer();
        _limits = new CaptureLimitInfo(
            MaxReferenceDepth: DebuggerSettings.DefaultMaxDepthToSerialize,
            MaxCollectionSize: DebuggerSettings.DefaultMaxNumberOfItemsInCollectionToCopy,
            MaxFieldCount: DebuggerSettings.DefaultMaxNumberOfFieldsToCopy,
            MaxLength: DebuggerSettings.DefaultMaxStringLength);

        _order = new Order(42, "pending", new Customer("Jane", new Address("1 Main St", "Paris", "75001")), 199.99m, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _numbers = [.. Enumerable.Range(0, 20)];

        _counts = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4, ["e"] = 5 };
        _values = [.. Enumerable.Range(0, 100).Select(i => i * 7)];
        _items = [.. _values];
        _wide = new WideObject();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        TracerHelper.CleanupGlobalTracer();
    }

    /// <summary>
    /// Ten root values across method entry and method exit.
    /// </summary>
    [Benchmark]
    public string MethodSnapshotWithSeveralRoots()
    {
        using var creator = CreateSnapshotCreator();
        creator.StartEntry();
        creator.CaptureArgument(_order, "order");
        creator.CaptureArgument(7, "quantity");
        creator.CaptureArgument("express", "shipping");
        creator.CaptureArgument(_numbers, "lineIds");
        creator.CaptureArgument(_counts, "counts");
        creator.EndEntry();

        creator.StartReturn();
        creator.CaptureLocal(_order, "@return");
        creator.CaptureLocal(3.5d, "discount");
        creator.CaptureLocal("ok", "status");
        creator.CaptureArgument(_order, "order");
        creator.CaptureArgument(7, "quantity");
        creator.EndReturn();
        return creator.Complete().GetSnapshotJson();
    }

    /// <summary>
    /// One int[100] argument.
    /// </summary>
    [Benchmark]
    public string PrimitiveArray()
    {
        using var creator = CreateSnapshotCreator();
        creator.StartEntry();
        creator.CaptureArgument(_values, "values");
        creator.EndEntry();
        return creator.Complete().GetSnapshotJson();
    }

    /// <summary>
    /// One List&lt;int&gt; argument with 100 items, which takes the generic collection path.
    /// </summary>
    [Benchmark]
    public string ListOfInts()
    {
        using var creator = CreateSnapshotCreator();
        creator.StartEntry();
        creator.CaptureArgument(_items, "items");
        creator.EndEntry();
        return creator.Complete().GetSnapshotJson();
    }

    /// <summary>
    /// One object argument with 20 int fields, the default field limit.
    /// </summary>
    [Benchmark]
    public string ObjectWithManyFields()
    {
        using var creator = CreateSnapshotCreator();
        creator.StartEntry();
        creator.CaptureArgument(_wide, "wide");
        creator.EndEntry();
        return creator.Complete().GetSnapshotJson();
    }

    private DebuggerSnapshotCreator CreateSnapshotCreator()
        => new(isFullSnapshot: true, ProbeLocation.Method, hasCondition: false, [], _limits, processTagsProvider: static () => null, serviceNameProvider: static () => "service");

    private sealed class Order
    {
        public Order(int id, string status, Customer customer, decimal total, DateTime createdAt)
        {
            Id = id;
            Status = status;
            Customer = customer;
            Total = total;
            CreatedAt = createdAt;
        }

        public int Id { get; }

        public string Status { get; }

        public Customer Customer { get; }

        public decimal Total { get; }

        public DateTime CreatedAt { get; }
    }

    private sealed class Customer
    {
        public Customer(string name, Address address)
        {
            Name = name;
            Address = address;
        }

        public string Name { get; }

        public Address Address { get; }
    }

    private sealed class Address
    {
        public Address(string street, string city, string zip)
        {
            Street = street;
            City = city;
            Zip = zip;
        }

        public string Street { get; }

        public string City { get; }

        public string Zip { get; }
    }

    private sealed class WideObject
    {
        public int P01 { get; } = 1;

        public int P02 { get; } = 2;

        public int P03 { get; } = 3;

        public int P04 { get; } = 4;

        public int P05 { get; } = 5;

        public int P06 { get; } = 6;

        public int P07 { get; } = 7;

        public int P08 { get; } = 8;

        public int P09 { get; } = 9;

        public int P10 { get; } = 10;

        public int P11 { get; } = 11;

        public int P12 { get; } = 12;

        public int P13 { get; } = 13;

        public int P14 { get; } = 14;

        public int P15 { get; } = 15;

        public int P16 { get; } = 16;

        public int P17 { get; } = 17;

        public int P18 { get; } = 18;

        public int P19 { get; } = 19;

        public int P20 { get; } = 20;
    }
}
