// <copyright file="ExtendedEvaluationDetailsTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Linq;
using Datadog.Trace.FeatureFlags;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tests.FeatureFlags;

public class ExtendedEvaluationDetailsTests
{
    [Fact]
    public void RoundTripsTheSharedCompactEnvelope()
    {
        var details = new ExtendedEvaluationDetails
        {
            ParentEvaluations =
            [
                new ParentEvaluationDetails
                {
                    FlagKey = "account-plan",
                    Value = "business",
                    ValueType = "string",
                    Variant = "business",
                    Reason = "SPLIT",
                    AllocationKey = "allocation",
                    DoLog = true,
                    IsPresentInAssignment = true,
                    SerialId = 7,
                },
            ],
        };

        var encoded = ExtendedEvaluationDetailsCodec.Encode(details);

        encoded.Should().NotBeNull();
        encoded.Should().Contain("\"v\":1").And.Contain("\"p\":").And.Contain("\"k\":\"account-plan\"");
        encoded.Should().NotContain("parentEvaluations").And.NotContain("flagKey");
        var decoded = ExtendedEvaluationDetailsCodec.Decode(encoded)!;
        decoded.ParentEvaluations.Should().ContainSingle().Which.Should().BeEquivalentTo(details.ParentEvaluations.Single());
    }

    [Fact]
    public void RejectsUnsupportedVersionsAndOversizedParentBatches()
    {
        ExtendedEvaluationDetailsCodec.Decode("{\"v\":2,\"p\":[]}").Should().BeNull();
        var oversized = new ExtendedEvaluationDetails
        {
            ParentEvaluations = Enumerable.Range(0, 65)
                                          .Select(i => new ParentEvaluationDetails { FlagKey = i.ToString(), Reason = "STATIC" })
                                          .ToList(),
        };
        ExtendedEvaluationDetailsCodec.Encode(oversized).Should().BeNull();
    }
}
