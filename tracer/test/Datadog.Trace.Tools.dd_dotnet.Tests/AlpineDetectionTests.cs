// <copyright file="AlpineDetectionTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.Tools.Shared.Linux;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Tools.dd_dotnet.Tests
{
    public class AlpineDetectionTests
    {
        [Theory]
        [InlineData("ID=alpine")]
        [InlineData("ID=\"alpine\"")]
        [InlineData("ID='alpine'")]
        [InlineData("NAME=\"Alpine Linux\"\nID=alpine\nVERSION_ID=3.22.0")]
        [InlineData("NAME=\"Docker Hardened Images (Alpine)\"\nID=dhi\nID_LIKE=alpine")]
        [InlineData("ID=dhi\nID_LIKE=\"alpine\"")]
        [InlineData("ID=something\nID_LIKE=\"foo alpine bar\"")]
        [InlineData("ID=something\nID_LIKE=\" foo  alpine \"")]
        public void IsAlpineOsRelease_ReturnsTrue(string osRelease)
        {
            AlpineDetection.IsAlpineOsRelease(osRelease.Split('\n')).Should().BeTrue();
        }

        [Theory]
        [InlineData("")]
        [InlineData("ID=debian")]
        [InlineData("ID=ubuntu\nID_LIKE=debian")]
        [InlineData("ID=\"rhel\"\nID_LIKE=\"fedora\"")]
        [InlineData("ID=dhi\nID_LIKE=debian")]
        [InlineData("ID=alpinelike")]
        [InlineData("ID_LIKE=\"notalpine\"")]
        [InlineData("NAME=\"Alpine Linux\"\nID=wolfi")]
        [InlineData("PRETTY_NAME=\"alpine\"")]
        public void IsAlpineOsRelease_ReturnsFalse(string osRelease)
        {
            AlpineDetection.IsAlpineOsRelease(osRelease.Split('\n')).Should().BeFalse();
        }
    }
}
