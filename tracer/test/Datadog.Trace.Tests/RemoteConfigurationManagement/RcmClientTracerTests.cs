// <copyright file="RcmClientTracerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.Collections.ObjectModel;
using Datadog.Trace.RemoteConfigurationManagement.Protocol;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.RemoteConfigurationManagement;

public class RcmClientTracerTests
{
    [Fact]
    public void Create_VersionTag_UsesAppVersion()
    {
        var tracer = RcmClientTracer.Create(
            runtimeId: "runtime-id",
            tracerVersion: "5.55.555", // gets overrode to be the _real_ tracer version
            target: new("my-service", "env", "1.2.3", ProcessTags: null),
            globalTags: new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()));

        tracer.Tags.Should().Contain("version:1.2.3");
        tracer.Tags.Should().NotContain("version:my-service");
    }

    [Fact]
    public void Create_NoVersionTag_WhenAppVersionIsNull()
    {
        var tracer = RcmClientTracer.Create(
            runtimeId: "runtime-id",
            tracerVersion: "5.55.555", // gets overrode to be the _real_ tracer version
            target: new("my-service", "env", AppVersion: null, ProcessTags: null),
            globalTags: new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()));

        tracer.Tags.Should().NotContain(t => t.StartsWith("version:"));
    }

    [Fact]
    public void NativeDefaultsKeepManagedTargetAndProcessTagOrder()
    {
        const string json = """
                            {
                              "runtime_id":"test",
                              "tracer_version":"1.0.0",
                              "service":null,
                              "env":null,
                              "app_version":null,
                              "tags":[],
                              "process_tags":["second:value","first:value"]
                            }
                            """;
        var tracer = JsonConvert.DeserializeObject<RcmClientTracer>(json);
        tracer.Should().NotBeNull();
        tracer.Service.Should().BeNull();
        tracer.Env.Should().BeNull();
        tracer.AppVersion.Should().BeNull();
        tracer.ProcessTags.Should().Equal("second:value", "first:value");

        var native = tracer.Target.WithNativeDefaults();

        native.Service.Should().BeEmpty();
        native.Env.Should().BeEmpty();
        native.AppVersion.Should().BeEmpty();
        native.ProcessTags.Should().Equal("second:value", "first:value");
        default(RcmClientTarget).WithNativeDefaults().ProcessTags.Should().BeEmpty();
    }
}
