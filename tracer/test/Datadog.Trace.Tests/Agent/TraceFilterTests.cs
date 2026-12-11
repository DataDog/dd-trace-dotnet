// <copyright file="TraceFilterTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using Datadog.Trace.Agent.DiscoveryService;
using Datadog.Trace.Agent.TraceSamplers;
using Datadog.Trace.OpenTelemetry.Traces;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Tests.Util;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.Agent;

public class TraceFilterTests
{
    [Fact]
    public void EmptyFilter_KeepsAllTraces()
    {
        var filter = new TraceFilter(AgentTraceFilterConfig.Empty);
        var span = CreateRootSpan();
        span.ResourceName = "GET /users";

        filter.ShouldKeepTrace(span).Should().BeTrue();
    }

    [Fact]
    public void IgnoreResources_RejectsMatchingResource()
    {
        var config = new AgentTraceFilterConfig(null, null, null, null, ["(GET|POST) /healthcheck", "GET /ping"]);
        var filter = new TraceFilter(config);

        var healthcheck = CreateRootSpan();
        healthcheck.ResourceName = "GET /healthcheck";
        filter.ShouldKeepTrace(healthcheck).Should().BeFalse();

        var ping = CreateRootSpan();
        ping.ResourceName = "GET /ping";
        filter.ShouldKeepTrace(ping).Should().BeFalse();

        var users = CreateRootSpan();
        users.ResourceName = "GET /users";
        filter.ShouldKeepTrace(users).Should().BeTrue();
    }

    [Fact]
    public void FilterTagsReject_RejectsMatchingTag()
    {
        var config = new AgentTraceFilterConfig(null, ["debug", "env:test"], null, null, null);
        var filter = new TraceFilter(config);

        // Key-only reject: any span with "debug" tag
        var debugSpan = CreateRootSpan();
        debugSpan.SetTag("debug", "true");
        filter.ShouldKeepTrace(debugSpan).Should().BeFalse();

        // Key:value reject
        var testSpan = CreateRootSpan();
        testSpan.SetTag("env", "test");
        filter.ShouldKeepTrace(testSpan).Should().BeFalse();

        // Different value: not rejected
        var prodSpan = CreateRootSpan();
        prodSpan.SetTag("env", "prod");
        filter.ShouldKeepTrace(prodSpan).Should().BeTrue();
    }

    [Fact]
    public void FilterTagsRequire_RejectsWhenMissing()
    {
        var config = new AgentTraceFilterConfig(["env:prod"], null, null, null, null);
        var filter = new TraceFilter(config);

        // Missing required tag: rejected
        var noEnvSpan = CreateRootSpan();
        filter.ShouldKeepTrace(noEnvSpan).Should().BeFalse();

        // Wrong value: rejected
        var testSpan = CreateRootSpan();
        testSpan.SetTag("env", "test");
        filter.ShouldKeepTrace(testSpan).Should().BeFalse();

        // Correct value: kept
        var prodSpan = CreateRootSpan();
        prodSpan.SetTag("env", "prod");
        filter.ShouldKeepTrace(prodSpan).Should().BeTrue();
    }

    [Fact]
    public void FilterTagsRegexReject_RejectsMatchingPattern()
    {
        var config = new AgentTraceFilterConfig(null, null, null, ["version:.*-beta"], null);
        var filter = new TraceFilter(config);

        // Tags set via Tags.SetTag go into the additional tags list
        // which is enumerated by EnumerateTags
        var betaSpan = CreateRootSpan();
        betaSpan.Tags.SetTag("version", "1.0.0-beta");
        filter.ShouldKeepTrace(betaSpan).Should().BeFalse();

        var stableSpan = CreateRootSpan();
        stableSpan.Tags.SetTag("version", "1.0.0");
        filter.ShouldKeepTrace(stableSpan).Should().BeTrue();
    }

    [Fact]
    public void FilterOrder_ResourceThenRejectThenRequire()
    {
        // Resource reject takes priority over require
        var config = new AgentTraceFilterConfig(
            FilterTagsRequire: ["env:prod"],
            FilterTagsReject: null,
            FilterTagsRegexRequire: null,
            FilterTagsRegexReject: null,
            IgnoreResourcesRegex: ["GET /healthcheck"]);
        var filter = new TraceFilter(config);

        // Even with correct required tag, resource reject wins
        var span = CreateRootSpan();
        span.ResourceName = "GET /healthcheck";
        span.SetTag("env", "prod");
        filter.ShouldKeepTrace(span).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, @"error.msg:.*timeout.*", true, "downstream timeout", false)]
    [InlineData(null, @"error.msg:.*timeout.*", true, "bad request", true)]
    [InlineData(null, @"error.msg:.*timeout.*", false, "downstream timeout", false)]
    [InlineData(null, @"error.msg:.*timeout.*", false, "bad request", true)]
    [InlineData(null, @"error.msg:.*timeout.*", false, null, true)]
    [InlineData(null, @"^error.msg$", true, "bad request", false)]
    [InlineData(null, @"^error.msg$", false, "bad request", false)]
    [InlineData(null, @"^error.msg$", false, null, true)]
    [InlineData(@"error.msg:^fatal:.*", null, true, "fatal: disk full", true)]
    [InlineData(@"error.msg:^fatal:.*", null, true, "warning: slow", false)]
    [InlineData(@"error.msg:^fatal:.*", null, false, "fatal: disk full", true)]
    [InlineData(@"error.msg:^fatal:.*", null, false, null, false)]
    public void FilterTagsRegex_ErrorMsg_MatchesStatusDescriptionAndFallbackTag(
        string requirePattern,
        string rejectPattern,
        bool isError,
        string errorMsg,
        bool expectedKeep)
    {
        var filter = new TraceFilter(new AgentTraceFilterConfig(
            null,
            null,
            requirePattern is not null ? [requirePattern] : null,
            rejectPattern is not null ? [rejectPattern] : null,
            null));

        var span = CreateRootSpan();
        if (isError)
        {
            span.SetStatus(Status.Error, errorMsg);
        }
        else if (errorMsg is not null)
        {
            span.SetTag(Tags.ErrorMsg, errorMsg);
        }
        else
        {
            span.SetStatus(Status.Ok);
        }

        filter.ShouldKeepTrace(span).Should().Be(expectedKeep);
    }

    private static Span CreateRootSpan()
    {
        var tracer = new StubDatadogTracer();
        var traceContext = new TraceContext(tracer);
        var context = new SpanContext(null, traceContext, "test-service");
        return new Span(context, DateTimeOffset.UtcNow);
    }
}
