// <copyright file="ActivityScopeStoreTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Threading.Tasks;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.Agent;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers.TestTracer;
using FluentAssertions;
using Moq;
using Xunit;
using SD = System.Diagnostics;
#if NET5_0_OR_GREATER
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.DuckTyping;
#endif

namespace Datadog.Trace.Tests.Activity;

public class ActivityScopeStoreTests
{
    [Fact]
    public async Task Legacy_AttachGetAndTake()
    {
        await using var tracer = CreateTracer();
        using var scope = (Scope)tracer.StartActive("span");
        var activity = new object();

        ActivityScopeStore.TryGetLegacy(activity, out _).Should().BeFalse();

        ActivityScopeStore.AttachLegacy(activity, scope);

        ActivityScopeStore.TryGetLegacy(activity, out var found).Should().BeTrue();
        found.Should().BeSameAs(scope);

        ActivityScopeStore.TryTakeLegacy(activity, out var taken).Should().BeTrue();
        taken.Should().BeSameAs(scope);
        ActivityScopeStore.TryTakeLegacy(activity, out _).Should().BeFalse("the scope can only be taken once");
        ActivityScopeStore.TryGetLegacy(activity, out _).Should().BeFalse();
    }

#if NET5_0_OR_GREATER
    [Fact]
    public async Task TryGet_ReturnsFalse_WhenNothingIsAttached()
    {
        await using var tracer = CreateTracer();
        using var activity = new SD.Activity("test").Start();
        var duck = activity.DuckCast<IActivity5>();

        ActivityScopeStore.TryGet(duck, out _).Should().BeFalse();
        ActivityScopeStore.TryTake(duck, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Attach_StoresTheScopeInAHolder_WithoutExposingItAsACustomProperty()
    {
        await using var tracer = CreateTracer();
        using var scope = (Scope)tracer.StartActive("span");
        using var activity = new SD.Activity("test").Start();
        var duck = activity.DuckCast<IActivity5>();

        ActivityScopeStore.Attach(duck, scope);

        duck.CustomProperties.Should().BeOfType<ActivityScopeHolder>();
        activity.GetCustomProperty(ActivityScopeStore.CustomPropertyKey).Should().BeNull();

        ActivityScopeStore.TryGet(duck, out var found).Should().BeTrue();
        found.Should().BeSameAs(scope);
    }

    [Fact]
    public async Task TryTake_ReturnsTheScopeOnce_AndClearsTheReference()
    {
        await using var tracer = CreateTracer();
        using var scope = (Scope)tracer.StartActive("span");
        using var activity = new SD.Activity("test").Start();
        var duck = activity.DuckCast<IActivity5>();

        ActivityScopeStore.Attach(duck, scope);

        ActivityScopeStore.TryTake(duck, out var taken).Should().BeTrue();
        taken.Should().BeSameAs(scope);

        ActivityScopeStore.TryTake(duck, out _).Should().BeFalse("the scope can only be taken once");
        ActivityScopeStore.TryGet(duck, out _).Should().BeFalse("a stopped Activity must not keep the scope alive");
    }

    [Fact]
    public async Task CustomerCustomProperties_SetAfterAttach_KeepWorking()
    {
        await using var tracer = CreateTracer();
        using var scope = (Scope)tracer.StartActive("span");
        using var activity = new SD.Activity("test").Start();
        var duck = activity.DuckCast<IActivity5>();
        var customerValue = new object();

        ActivityScopeStore.Attach(duck, scope);
        activity.SetCustomProperty("customer", customerValue);

        activity.GetCustomProperty("customer").Should().BeSameAs(customerValue);
        ActivityScopeStore.TryTake(duck, out var taken).Should().BeTrue();
        taken.Should().BeSameAs(scope);
        activity.GetCustomProperty("customer").Should().BeSameAs(customerValue);
    }

    [Fact]
    public async Task CustomerCustomProperties_SetBeforeAttach_ArePreserved()
    {
        await using var tracer = CreateTracer();
        using var scope = (Scope)tracer.StartActive("span");
        using var activity = new SD.Activity("test");
        var customerValue = new object();
        activity.SetCustomProperty("customer", customerValue);
        activity.Start();
        var duck = activity.DuckCast<IActivity5>();

        ActivityScopeStore.Attach(duck, scope);

        activity.GetCustomProperty("customer").Should().BeSameAs(customerValue);
        ActivityScopeStore.TryGet(duck, out var found).Should().BeTrue();
        found.Should().BeSameAs(scope);

        ActivityScopeStore.TryTake(duck, out var taken).Should().BeTrue();
        taken.Should().BeSameAs(scope);
        activity.GetCustomProperty(ActivityScopeStore.CustomPropertyKey).Should().BeNull();
        activity.GetCustomProperty("customer").Should().BeSameAs(customerValue);
    }
#endif

    // The store doesn't use Tracer.Instance, so a local tracer is enough to create scopes
    private static ScopedTracer CreateTracer()
        => TracerHelper.Create(new TracerSettings(), agentWriter: Mock.Of<IAgentWriter>());
}
