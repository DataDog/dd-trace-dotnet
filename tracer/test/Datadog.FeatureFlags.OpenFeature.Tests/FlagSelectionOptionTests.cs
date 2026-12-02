// <copyright file="FlagSelectionOptionTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Datadog.FeatureFlags.OpenFeature.Tests;

public class FlagSelectionOptionTests
{
    [Fact]
    public void TheConstructorHandsACopyOfTheSelectionToTheTracer()
    {
        var tags = new List<string> { "checkout", "mobile" };
        string[] keyPatterns = ["checkout.*"];
        var options = new DatadogProviderOptions { FlagSelection = new FlagSelection { Tags = tags, KeyPatterns = keyPatterns } };
        var bridge = new BridgeRecorder();

        using var provider = new DatadogProvider(options, bridge.Set, bridge.Release);
        tags.Add("added-later");
        keyPatterns[0] = "changed-later";
        options.FlagSelection.Tags = ["replaced-later"];
        options.FlagSelection = null;

        bridge.Calls.Should().ContainSingle();
        bridge.Calls[0].Tags.Should().Equal("checkout", "mobile");
        bridge.Calls[0].KeyPatterns.Should().Equal("checkout.*");
        bridge.Calls[0].KeyPatterns.Should().NotBeSameAs(keyPatterns);
    }

    [Fact]
    public void AProviderWithoutASelectionStillClaims()
    {
        var bridge = new BridgeRecorder();

        using var provider = new DatadogProvider(new DatadogProviderOptions(), bridge.Set, bridge.Release);

        bridge.Calls.Should().ContainSingle().Which.Should().Be((null, null));
    }

    [Fact]
    public void ANullListIsAbsent()
    {
        var bridge = new BridgeRecorder();

        using var provider = new DatadogProvider(new DatadogProviderOptions { FlagSelection = new FlagSelection { KeyPatterns = ["checkout.*"] } }, bridge.Set, bridge.Release);

        bridge.Calls[0].Tags.Should().BeNull();
        bridge.Calls[0].KeyPatterns.Should().Equal("checkout.*");
    }

    [Fact]
    public void NullElementsReachTheTracerToBeRejected()
    {
        var bridge = new BridgeRecorder();

        using var provider = new DatadogProvider(new DatadogProviderOptions { FlagSelection = new FlagSelection { Tags = ["mobile", null!] } }, bridge.Set, bridge.Release);

        bridge.Calls[0].Tags.Should().Equal("mobile", null);
    }

    [Theory]
    [InlineData(ExperimentationOptOutMode.Disabled, false)]
    [InlineData(ExperimentationOptOutMode.Immediate, true)]
    public void ASelectionCombinesWithAnOptOutMode(ExperimentationOptOutMode mode, bool immediate)
    {
        var bridge = new BridgeRecorder();
        var options = new DatadogProviderOptions { FlagSelection = new FlagSelection { Tags = ["mobile"] }, ExperimentationOptOutMode = mode };

        using var provider = new DatadogProvider(options, bridge.Set, bridge.Release);
        // The mode is copied at construction, so flipping it afterwards must have no effect.
        options.ExperimentationOptOutMode = immediate ? ExperimentationOptOutMode.Disabled : ExperimentationOptOutMode.Immediate;

        provider.ExperimentationOptOutImmediate.Should().Be(immediate);
        bridge.Calls.Should().ContainSingle().Which.Tags.Should().Equal("mobile");
    }

    [Fact]
    public void AnUnsupportedOptOutModeLeavesNoClaim()
    {
        var bridge = new BridgeRecorder();
        var options = new DatadogProviderOptions { FlagSelection = new FlagSelection { Tags = ["mobile"] }, ExperimentationOptOutMode = (ExperimentationOptOutMode)99 };

        FluentActions.Invoking(() => new DatadogProvider(options, bridge.Set, bridge.Release))
                     .Should().Throw<ArgumentOutOfRangeException>();
        bridge.Calls.Should().BeEmpty();
    }

    [Fact]
    public void TheOptionsConstructorRequiresOptions()
        => FluentActions.Invoking(() => new DatadogProvider((DatadogProviderOptions)null!))
                        .Should().Throw<ArgumentNullException>().WithParameterName("options");

    [Fact]
    public void WithoutATracerThatSupportsItTheSelectionIsIgnored()
    {
        FeatureFlagsSdk.SetFlagSelection(["mobile"], null).Should().BeFalse("an older tracer leaves the stub's default body in place");

        var create = () => new DatadogProvider(new DatadogProviderOptions { FlagSelection = new FlagSelection { Tags = ["mobile"] } });

        create.Should().NotThrow().Which.Dispose();
    }

    [Fact]
    public async Task ShutdownReleasesTheClaimOnce()
    {
        var bridge = new BridgeRecorder();
        var provider = new DatadogProvider(new DatadogProviderOptions(), bridge.Set, bridge.Release);

        await provider.ShutdownAsync();
        bridge.Releases.Should().Be(1);
        await provider.ShutdownAsync();

        bridge.Releases.Should().Be(1);
    }

    [Fact]
    public void DisposeReleasesTheClaimOnce()
    {
        var bridge = new BridgeRecorder();
        var provider = new DatadogProvider(new DatadogProviderOptions(), bridge.Set, bridge.Release);

        provider.Dispose();
        bridge.Releases.Should().Be(1);
        provider.Dispose();

        bridge.Releases.Should().Be(1);
    }

    [Theory]
    [CombinatorialData]
    public async Task ShutdownAndDisposeReleaseTheClaimOnceTogether(bool shutdownFirst)
    {
        var bridge = new BridgeRecorder();
        var provider = new DatadogProvider(new DatadogProviderOptions(), bridge.Set, bridge.Release);

        if (shutdownFirst)
        {
            await provider.ShutdownAsync();
            provider.Dispose();
        }
        else
        {
            provider.Dispose();
            await provider.ShutdownAsync();
        }

        bridge.Releases.Should().Be(1);
    }

    private sealed class BridgeRecorder
    {
        public List<(string?[]? Tags, string?[]? KeyPatterns)> Calls { get; } = [];

        public int Releases { get; private set; }

        public bool Set(string?[]? tags, string?[]? keyPatterns)
        {
            Calls.Add((tags, keyPatterns));
            return true;
        }

        public void Release() => Releases++;
    }
}
