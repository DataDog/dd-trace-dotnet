// <copyright file="WafCompatibilityTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using Datadog.Trace.AppSec.Waf.NativeBindings;
using Datadog.Trace.Security.Unit.Tests.Utils;
using FluentAssertions;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests
{
    [Collection(nameof(SecuritySequentialTests))]
    public class WafCompatibilityTests
    {
        [Theory]
        [InlineData("1.3.0")]
        [InlineData("1.10.0")]
        [InlineData("1.30.0")]
        [InlineData("2")]
        [InlineData("2.0")]
        [InlineData("2.0.1.4")]
        [InlineData("two.0.1")]
        [InlineData("2.x.1")]
        [InlineData("")]
        [InlineData(null)]
        public void RejectsUnsupportedVersions(string version)
            => WafLibraryInvoker.IsVersionCompatible(version).Should().BeFalse();

        [Theory]
        [InlineData("2.0.0")]
        [InlineData("2.0.1")]
        [InlineData("3.1.0")]
        public void AcceptsSupportedVersions(string version)
            => WafLibraryInvoker.IsVersionCompatible(version).Should().BeTrue();

        [Fact]
        public void LoadsTheBundledLibrary()
        {
            var result = WafLibraryInvoker.Initialize();

            result.Success.Should().BeTrue();
            WafLibraryInvoker.IsVersionCompatible(result.WafLibraryInvoker.GetVersion()).Should().BeTrue();
        }
    }
}
