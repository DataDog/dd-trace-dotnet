// <copyright file="FlagEvalEVPHookTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Datadog.Trace.FeatureFlags;
using Datadog.Trace.FeatureFlags.FlagEvaluation;
using FluentAssertions;
using OpenFeature.Constant;
using OpenFeature.Model;
using Xunit;

namespace Datadog.FeatureFlags.OpenFeature.Tests;

public class FlagEvalEVPHookTests
{
    [Fact]
    public async Task ParentBatchIsPublishedBeforeRootWithHookContextAndLeafErrors()
    {
        var fixture = new Fixture();
        var extended = new ExtendedEvaluationDetails
        {
            ParentEvaluations =
            [
                new ParentEvaluationDetails { FlagKey = "successful", Variant = "on", Reason = "STATIC" },
                new ParentEvaluationDetails { FlagKey = "missing", Reason = "ERROR", ErrorCode = "FLAG_NOT_FOUND" },
            ],
        };
        var metadata = new ImmutableMetadata(new Dictionary<string, object>
        {
            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = true,
            [FeatureFlagMetadataKeys.EvaluationTimestampMs] = 1234d,
            [FeatureFlagMetadataKeys.ExtendedEvaluationDetails] = ExtendedEvaluationDetailsCodec.Encode(extended)!,
            ["errorCode"] = "GENERAL",
        });
        var details = new FlagEvaluationDetails<bool>("root", false, ErrorType.General, "error", null, "root failed", metadata);

        await fixture.Hook.FinallyAsync(Context(), details);

        fixture.Events.Should().Equal(
            ("successful", null),
            ("missing", "FLAG_NOT_FOUND"),
            ("flag", "GENERAL"));
        fixture.TargetingKey.Should().Be("subject");
        fixture.Attributes.Should().Contain("country", "US");
        fixture.Captures.Should().Be(1, "the shared hook context is detached once for the completed graph");
    }

    [Fact]
    public async Task FinallyUsesTheHookEvaluationContext()
    {
        var fixture = new Fixture();
        var first = Details(true);
        var second = Details(false);

        await fixture.Hook.FinallyAsync(Context(EvaluationContext.Builder().Set("targetingKey", "second").Set("country", "FR").Build()), second);
        fixture.TargetingKey.Should().Be("second");
        fixture.Attributes.Should().BeNull();
        fixture.Consent.Should().BeFalse();
        await fixture.Hook.FinallyAsync(Context(EvaluationContext.Builder().Set("targetingKey", "first").Set("country", "GB").Build()), first);
        fixture.TargetingKey.Should().Be("first");
        fixture.Attributes.Should().BeEquivalentTo(new Dictionary<string, object?> { ["country"] = "GB" });
        fixture.Consent.Should().BeTrue();
        fixture.Captures.Should().Be(1, "protected evaluations must not snapshot attributes");
        fixture.Enqueues.Should().Be(2);
    }

    [Fact]
    public async Task UnavailableDeliveryDoesNotSnapshotContext()
    {
        var fixture = new Fixture { Available = false };
        var details = Details(true);
        await fixture.Hook.FinallyAsync(Context(), details);

        fixture.Enqueues.Should().Be(0);
        fixture.Captures.Should().Be(0);
    }

    [Theory]
    [InlineData("GENERAL")]
    [InlineData("PARSE_ERROR")]
    public async Task EvaluatorErrorMetadataReachesEventsWithoutChangingProviderResult(string code)
    {
        var fixture = new Fixture();
        // Evaluator failures carry a descriptive message separately from their stable code.
        var resolution = FeatureFlagsSdk.GetResolutionDetails("flag", false, new FailedEvaluation(code), 1234, deferredExposure: false);
        var details = new FlagEvaluationDetails<bool>(
            resolution.FlagKey,
            resolution.Value,
            resolution.ErrorType,
            resolution.Reason,
            resolution.Variant,
            resolution.ErrorMessage,
            resolution.FlagMetadata);

        await fixture.EvaluateAndCompleteAsync(Context(), details);

        resolution.Value.Should().BeFalse();
        resolution.ErrorType.Should().Be(ErrorType.None, "the EVP fix must not change existing provider results");
        resolution.Reason.Should().Be("error");
        resolution.ErrorMessage.Should().Be("private-evaluator-error");
        fixture.Enqueues.Should().Be(1);
        fixture.ErrorCode.Should().Be(code);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task EvaluationFeaturesReachTheTracerOnlyWhenItAcceptsThem(bool tracerAccepts, bool splitHasFeatures)
    {
        var fixture = new Fixture { AcceptsFeatures = tracerAccepts };
        var metadata = new Dictionary<string, string> { ["__dd_allocation_key"] = "allocation", [FeatureFlagMetadataKeys.FeaturePrefix + "holdout.key"] = "hook-only" };
        if (splitHasFeatures)
        {
            metadata[FeatureFlagMetadataKeys.EvaluationFeaturePrefix + "holdout.key"] = "h1";
            metadata[FeatureFlagMetadataKeys.EvaluationFeaturePrefix + "holdout.should_include_in_holdout_analysis"] = "false";
            metadata[FeatureFlagMetadataKeys.FeatureTypes] = "42:holdout.should_include_in_holdout_analysisb";
        }

        var resolution = FeatureFlagsSdk.GetResolutionDetails("flag", false, new MetadataEvaluation(metadata), 1234, deferredExposure: false);
        var details = new FlagEvaluationDetails<bool>(resolution.FlagKey, resolution.Value, resolution.ErrorType, resolution.Reason, resolution.Variant, resolution.ErrorMessage, resolution.FlagMetadata);

        await fixture.EvaluateAndCompleteAsync(Context(), details);

        var featurePath = tracerAccepts && splitHasFeatures;
        fixture.FeatureEnqueues.Should().Be(featurePath ? 1 : 0);
        fixture.Enqueues.Should().Be(featurePath ? 0 : 1, "the evaluation is counted exactly once either way");
        fixture.FlagKey.Should().Be("flag");
        if (featurePath)
        {
            fixture.Features.Should().BeEquivalentTo(new Dictionary<string, object?> { ["holdout.key"] = "h1", ["holdout.should_include_in_holdout_analysis"] = false });
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("PARSE_ERROR")]
    public async Task TheFeaturePathForwardsEveryFieldTheFastPathDoes(string? errorCode)
    {
        var metadata = new Dictionary<string, string>
        {
            ["__dd_allocation_key"] = "allocation",
            [FeatureFlagMetadataKeys.ObserveFullEvaluationData] = "true",
            [FeatureFlagMetadataKeys.EvaluationFeaturePrefix + "holdout.key"] = "h1",
        };
        if (errorCode is not null)
        {
            metadata["errorCode"] = errorCode;
        }

        var resolution = FeatureFlagsSdk.GetResolutionDetails("flag", false, new MetadataEvaluation(metadata), 1234, deferredExposure: false);
        var details = new FlagEvaluationDetails<bool>(resolution.FlagKey, resolution.Value, resolution.ErrorType, resolution.Reason, resolution.Variant, resolution.ErrorMessage, resolution.FlagMetadata);
        var fast = new Fixture { AcceptsFeatures = false };
        var slow = new Fixture { AcceptsFeatures = true };

        await fast.EvaluateAndCompleteAsync(Context(), details);
        await slow.EvaluateAndCompleteAsync(Context(), details);

        fast.Enqueues.Should().Be(1);
        slow.FeatureEnqueues.Should().Be(1);
        slow.Variant.Should().Be("on").And.Be(fast.Variant);
        slow.AllocationKey.Should().Be("allocation").And.Be(fast.AllocationKey);
        slow.TargetingKey.Should().Be(fast.TargetingKey);
        slow.EvalTimeMs.Should().Be(1234).And.Be(fast.EvalTimeMs);
        slow.Consent.Should().BeTrue().And.Be(fast.Consent);
        slow.ErrorCode.Should().Be(errorCode).And.Be(fast.ErrorCode);
        slow.Attributes.Should().BeEquivalentTo(fast.Attributes);
        slow.OmissionReasons.Should().Be(fast.OmissionReasons);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("FLAG_NOT_FOUND", "FLAG_NOT_FOUND")]
    [InlineData("INVALID_CONTEXT", "INVALID_CONTEXT")]
    [InlineData("PROVIDER_FATAL", "PROVIDER_FATAL")]
    [InlineData("PROVIDER_NOT_READY", "PROVIDER_NOT_READY")]
    [InlineData("TARGETING_KEY_MISSING", "TARGETING_KEY_MISSING")]
    [InlineData("TYPE_MISMATCH", "TYPE_MISMATCH")]
    [InlineData("private-evaluator-error", "GENERAL")]
    [InlineData(123, null)]
    public async Task MetadataErrorFallbackEmitsOnlyStableCodes(object? metadataError, string? expected)
    {
        var fixture = new Fixture();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(false, metadataError: metadataError));

        fixture.Enqueues.Should().Be(1);
        fixture.ErrorCode.Should().Be(expected);
    }

    [Fact]
    public async Task ExplicitErrorTypeTakesPrecedenceOverMetadata()
    {
        var fixture = new Fixture();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(false, error: ErrorType.TypeMismatch, metadataError: "GENERAL"));

        fixture.ErrorCode.Should().Be("TYPE_MISMATCH");
    }

    [Fact]
    public async Task CapacityRejectionPrecedesSnapshot()
    {
        var fixture = new Fixture { Available = false, ThrowOnSnapshot = true };

        await fixture.EvaluateAndCompleteAsync(Context(), Details(true));

        fixture.Captures.Should().Be(0);
        fixture.Enqueues.Should().Be(0);
        fixture.Errors.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData("true")]
    [InlineData(1)]
    public async Task OnlyBooleanTrueCapturesContext(object? consent)
    {
        var fixture = new Fixture { ThrowOnSnapshot = true };

        await fixture.EvaluateAndCompleteAsync(Context(), Details(consent));

        fixture.Captures.Should().Be(0);
        fixture.Enqueues.Should().Be(1);
        fixture.Consent.Should().BeFalse();
        fixture.Attributes.Should().BeNull();
        fixture.Errors.Should().Be(0);
    }

    [Fact]
    public async Task FullConsentCapturesContextAndPreservesEvaluationMetadata()
    {
        var fixture = new Fixture();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(true, timestamp: 1234d));

        fixture.Captures.Should().Be(1);
        fixture.Enqueues.Should().Be(1);
        fixture.Consent.Should().BeTrue();
        fixture.Attributes.Should().BeEquivalentTo(new Dictionary<string, object?> { ["country"] = "US" });
        fixture.TargetingKey.Should().Be("subject");
        fixture.FlagKey.Should().Be("flag");
        fixture.AllocationKey.Should().Be("allocation");
        fixture.EvalTimeMs.Should().Be(1234);
        fixture.OmissionReasons.Should().Be(0);
    }

    [Fact]
    public async Task SnapshotFailurePreservesObservationWithoutAttributes()
    {
        var fixture = new Fixture { ThrowOnSnapshot = true };

        await fixture.EvaluateAndCompleteAsync(Context(), Details(true));

        fixture.Enqueues.Should().Be(1);
        fixture.Attributes.Should().BeNull();
        fixture.OmissionReasons.Should().Be((int)ContextOmissionReason.SnapshotError);
        fixture.Errors.Should().Be(0, "snapshot omissions are counted by enqueue, not twice as hook errors");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("on")]
    public async Task VariantPresenceIsPreserved(string? variant)
    {
        var fixture = new Fixture();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(false, variant: variant));

        fixture.Variant.Should().Be(variant);
        fixture.Enqueues.Should().Be(1);
    }

    [Theory]
    [InlineData(false, ErrorType.General, "", null)]
    [InlineData(false, ErrorType.ProviderNotReady, "", null)]
    [InlineData(false, ErrorType.None, "", "")]
    [InlineData(false, ErrorType.General, "on", "on")]
    [InlineData(true, ErrorType.General, "", "")]
    public async Task OnlySdkGeneratedErrorVariantsBecomeRuntimeDefaults(bool providerResult, ErrorType error, string variant, string? expected)
    {
        var fixture = new Fixture();
        var details = providerResult ? Details(false, variant, error) : new FlagEvaluationDetails<bool>("flag", false, error, Reason.Error, variant);

        await fixture.EvaluateAndCompleteAsync(Context(), details);

        fixture.Variant.Should().Be(expected);
        fixture.Enqueues.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task MissingAndEmptyTargetingKeysRemainDistinct(string? targetingKey)
    {
        var fixture = new Fixture();
        var builder = EvaluationContext.Builder();
        if (targetingKey is not null)
        {
            builder.Set("targetingKey", targetingKey);
        }

        var context = new HookContext<bool>("flag", false, FlagValueType.Boolean, new ClientMetadata("client", "1"), new Metadata("provider"), builder.Build());

        await fixture.EvaluateAndCompleteAsync(context, Details(false));

        fixture.TargetingKey.Should().Be(targetingKey);
        fixture.Enqueues.Should().Be(1);
    }

    [Fact]
    public async Task SnapshotOmissionReasonsReachEnqueue()
    {
        var fixture = new Fixture();
        var context = new HookContext<bool>(
            "flag",
            false,
            FlagValueType.Boolean,
            new ClientMetadata("client", "1"),
            new Metadata("provider"),
            EvaluationContext.Builder().Set("oversized", new string('v', 257)).Build());

        await fixture.EvaluateAndCompleteAsync(context, Details(true));

        fixture.Enqueues.Should().Be(1);
        fixture.Attributes.Should().BeEmpty();
        fixture.OmissionReasons.Should().Be((int)ContextOmissionReason.MaxValueLength);
        fixture.Errors.Should().Be(0);
    }

    [Theory]
    [InlineData(ErrorType.None, null)]
    [InlineData(ErrorType.FlagNotFound, "FLAG_NOT_FOUND")]
    [InlineData(ErrorType.InvalidContext, "INVALID_CONTEXT")]
    [InlineData(ErrorType.ParseError, "PARSE_ERROR")]
    [InlineData(ErrorType.ProviderFatal, "PROVIDER_FATAL")]
    [InlineData(ErrorType.ProviderNotReady, "PROVIDER_NOT_READY")]
    [InlineData(ErrorType.TargetingKeyMissing, "TARGETING_KEY_MISSING")]
    [InlineData(ErrorType.TypeMismatch, "TYPE_MISMATCH")]
    [InlineData(ErrorType.General, "GENERAL")]
    [InlineData((ErrorType)999, "GENERAL")]
    public async Task ErrorUsesStableCodeNotMessage(ErrorType error, string? expected)
    {
        var fixture = new Fixture();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(true, error: error));

        fixture.Enqueues.Should().Be(1);
        fixture.ErrorCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1234")]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1d)]
    [InlineData(1234.5d)]
    [InlineData(double.MaxValue)]
    public async Task InvalidTimestampFallsBackToHookTime(object? timestamp)
    {
        var fixture = new Fixture();
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await fixture.EvaluateAndCompleteAsync(Context(), Details(false, timestamp: timestamp));

        fixture.EvalTimeMs.Should().BeInRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        fixture.Enqueues.Should().Be(1);
    }

    [Fact]
    public async Task MissingMetadataIsProtected()
    {
        var fixture = new Fixture { ThrowOnSnapshot = true };
        var details = new FlagEvaluationDetails<bool>("flag", false, ErrorType.ProviderNotReady, null, null);

        await fixture.EvaluateAndCompleteAsync(Context(), details);

        fixture.Enqueues.Should().Be(1);
        fixture.Consent.Should().BeFalse();
        fixture.Captures.Should().Be(0);
        fixture.AllocationKey.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HookAndMetricSinkFailuresCannotEscape(bool failCapacity)
    {
        var fixture = new Fixture { ThrowOnCapacity = failCapacity, ThrowOnEnqueue = !failCapacity, ThrowOnError = true };

        await fixture.EvaluateAndCompleteAsync(Context(), Details(true));

        fixture.Errors.Should().Be(1);
    }

    [Fact]
    public async Task UninstrumentedProviderSkipsEvaluationEventHookAndMetadata()
    {
        using var provider = new DatadogProvider();
        provider.GetProviderHooks().OfType<FlagEvalEVPHook>().Should().BeEmpty();
        var result = await provider.ResolveBooleanValueAsync("flag", false);
        result.Value.Should().BeFalse();
        result.ErrorType.Should().Be(ErrorType.ProviderNotReady);
        result.FlagMetadata.Should().BeNull();
    }

    private static HookContext<bool> Context(EvaluationContext? evaluationContext = null) => new(
        "flag",
        false,
        FlagValueType.Boolean,
        new ClientMetadata("client", "1"),
        new Metadata("provider"),
        evaluationContext ?? EvaluationContext.Builder().Set("targetingKey", "subject").Set("country", "US").Build());

    private static FlagEvaluationDetails<bool> Details(object? consent, string? variant = "on", ErrorType error = ErrorType.None, object? timestamp = null, object? metadataError = null)
    {
        var metadata = new Dictionary<string, object> { ["__dd_allocation_key"] = "allocation" };
        if (consent is not null)
        {
            metadata[FeatureFlagMetadataKeys.ObserveFullEvaluationData] = consent;
        }

        if (timestamp is not null)
        {
            metadata[FeatureFlagMetadataKeys.EvaluationTimestampMs] = timestamp;
        }

        if (metadataError is not null)
        {
            metadata["errorCode"] = metadataError;
        }

        return new FlagEvaluationDetails<bool>("flag", true, error, "static", variant, "pii-error-canary", new ImmutableMetadata(metadata));
    }

    private sealed class MetadataEvaluation(IDictionary<string, string> metadata) : IEvaluation
    {
        public string FlagKey => "flag";

        public object Value => true;

        public EvaluationReason Reason => EvaluationReason.Static;

        public string? Variant => "on";

        public string? Error => null;

        public IDictionary<string, string>? FlagMetadata => metadata;
    }

    private sealed class FailedEvaluation(string errorCode) : IEvaluation
    {
        public string FlagKey => "flag";

        public object Value => false;

        public EvaluationReason Reason => EvaluationReason.Error;

        public string? Variant => null;

        public string? Error => "private-evaluator-error";

        public IDictionary<string, string>? FlagMetadata => new Dictionary<string, string> { ["errorCode"] = errorCode };
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            Hook = new FlagEvalEVPHook(
                () => ThrowOnCapacity ? throw new InvalidOperationException("pii-canary") : Available,
                (flag, variant, allocation, target, time, error, attrs, flags) =>
                {
                    if (ThrowOnEnqueue)
                    {
                        throw new InvalidOperationException("pii-canary");
                    }

                    Enqueues++;
                    Events.Add((flag, error));
                    FlagKey = flag;
                    Variant = variant;
                    AllocationKey = allocation;
                    TargetingKey = target;
                    EvalTimeMs = time;
                    Consent = (flags & FlagEvaluationBridge.ObserveFullEvaluationData) != 0;
                    ErrorCode = error;
                    Attributes = attrs;
                    OmissionReasons = flags & ~FlagEvaluationBridge.ObserveFullEvaluationData;
                },
                () =>
                {
                    Errors++;
                    if (ThrowOnError)
                    {
                        throw new InvalidOperationException("pii-canary");
                    }
                },
                Capture,
                () => AcceptsFeatures,
                (flag, variant, allocation, target, time, error, attrs, features, flags) =>
                {
                    if (ThrowOnEnqueue)
                    {
                        throw new InvalidOperationException("pii-canary");
                    }

                    FeatureEnqueues++;
                    Events.Add((flag, error));
                    FlagKey = flag;
                    Variant = variant;
                    AllocationKey = allocation;
                    TargetingKey = target;
                    EvalTimeMs = time;
                    Consent = (flags & FlagEvaluationBridge.ObserveFullEvaluationData) != 0;
                    ErrorCode = error;
                    Attributes = attrs;
                    Features = features;
                    OmissionReasons = flags & ~FlagEvaluationBridge.ObserveFullEvaluationData;
                });
        }

        public FlagEvalEVPHook Hook { get; }

        public List<(string FlagKey, string? Error)> Events { get; } = [];

        public bool AcceptsFeatures { get; set; } = true;

        public int FeatureEnqueues { get; private set; }

        public IReadOnlyDictionary<string, object?>? Features { get; private set; }

        public bool Available { get; set; } = true;

        public bool ThrowOnSnapshot { get; set; }

        public bool ThrowOnCapacity { get; set; }

        public bool ThrowOnEnqueue { get; set; }

        public bool ThrowOnError { get; set; }

        public int Captures { get; private set; }

        public int Enqueues { get; private set; }

        public int Errors { get; private set; }

        public string? FlagKey { get; private set; }

        public string? Variant { get; private set; }

        public string? AllocationKey { get; private set; }

        public string? TargetingKey { get; private set; }

        public long EvalTimeMs { get; private set; }

        public bool Consent { get; private set; }

        public string? ErrorCode { get; private set; }

        public IReadOnlyDictionary<string, object?>? Attributes { get; private set; }

        public int OmissionReasons { get; private set; }

        public ValueTask EvaluateAndCompleteAsync(HookContext<bool> context, FlagEvaluationDetails<bool> details)
        {
            return Hook.FinallyAsync(context, details);
        }

        private IReadOnlyDictionary<string, object?> Capture(EvaluationContext? context, out int reasons)
        {
            Captures++;
            if (ThrowOnSnapshot)
            {
                throw new InvalidOperationException("pii-canary");
            }

            return FlagEvaluationContextSnapshot.Capture(context, out reasons);
        }
    }
}
