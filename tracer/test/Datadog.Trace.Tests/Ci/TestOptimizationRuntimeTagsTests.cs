// <copyright file="TestOptimizationRuntimeTagsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.Ci;
using Datadog.Trace.Ci.CiEnvironment;
using Datadog.Trace.Ci.Configuration;
using Datadog.Trace.Ci.Tagging;
using Datadog.Trace.Ci.Tags;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.Logging;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Tests.Ci;

[Collection(nameof(TracerInstanceTestCollection))]
public class TestOptimizationRuntimeTagsTests : SettingsTestsBase
{
    private const string DetectedOSVersion = "detected-os-version";

    [Fact]
    public void SetTagsReplacesTagsSetBeforeOnTheSpan()
    {
        var tags = new TestModuleSpanTags { OSVersion = "from-dd-tags", RuntimeVersion = "detected" };
        using var scope = Tracer.Instance.StartActiveInternal("runtime-tags", tags: tags);

        CreateTestOptimization("{\"os.version\":\"6.12.0\"}").Object.Settings.RuntimeTags.SetTags(scope.Span);

        tags.OSVersion.Should().Be("6.12.0");
        tags.RuntimeVersion.Should().Be("detected");
    }

    [Fact]
    public void TestModuleReportsOverriddenValues()
    {
        var testOptimization = CreateTestOptimization("{\"os.version\":\"6.12.0\",\"runtime.version\":\"8.0.0\"}");
        testOptimization.Setup(x => x.IsRunning).Returns(true);
        testOptimization.Setup(x => x.Log).Returns(DatadogLogging.GetLoggerFor<TestOptimizationRuntimeTagsTests>());
        testOptimization.Setup(x => x.RunId).Returns(Guid.NewGuid().ToString("N"));
        testOptimization.Setup(x => x.CIValues).Returns(CIEnvironmentValues.Instance);
        var previousTestOptimization = TestOptimization.Instance;
        TestOptimization.Instance = testOptimization.Object;
        TestSession? session = null;
        TestModule? module = null;
        try
        {
            session = TestSession.GetOrCreate("dotnet test", workingDirectory: null, framework: "xunit", startDate: null);
            session.Tags.GetTag(CommonTags.OSVersion).Should().Be("6.12.0");
            session.Tags.GetTag(CommonTags.RuntimeVersion).Should().Be("8.0.0");
            module = session.CreateModule("runtime-tags");
            module.Tags.OSVersion.Should().Be("6.12.0");
            module.Tags.RuntimeVersion.Should().Be("8.0.0");
            module.Tags.OSPlatform.Should().Be(FrameworkDescription.Instance.OSPlatform);
            module.Tags.RuntimeName.Should().Be(FrameworkDescription.Instance.Name);
        }
        finally
        {
            module?.Close();
            session?.Close(TestStatus.Pass);
            TestOptimization.Instance = previousTestOptimization;
        }
    }

    private Mock<ITestOptimization> CreateTestOptimization(string? runtimeTags)
    {
        var settings = new TestOptimizationSettings(
            CreateConfigurationSource((ConfigurationKeys.CIVisibility.TestOptimizationRuntimeTags, runtimeTags)),
            NullConfigurationTelemetry.Instance);
        var hostInfo = new Mock<ITestOptimizationHostInfo>();
        hostInfo.Setup(x => x.GetOperatingSystemVersion()).Returns(DetectedOSVersion);
        var testOptimization = new Mock<ITestOptimization>();
        testOptimization.Setup(x => x.Settings).Returns(settings);
        testOptimization.Setup(x => x.HostInfo).Returns(hostInfo.Object);
        return testOptimization;
    }
}
