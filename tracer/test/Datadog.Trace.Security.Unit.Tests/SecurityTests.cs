// <copyright file="SecurityTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Threading.Tasks;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Rcm;
using Datadog.Trace.AppSec.Rcm.Models.Asm;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.Waf.ReturnTypes.Managed;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.RemoteConfigurationManagement;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests
{
    public class SecurityTests
    {
        private const string SecurityResponseId = "00000000-0000-0000-0000-000000000000";

        [Fact]
        public void DefaultBehavior()
        {
            var target = new AppSec.Security();
            var action = target.GetBlockingAction(["wrong"], null, null);
            action.StatusCode.Should().Be(403);
            action.ResponseContent.Should().Be(SecurityConstants.BlockedJsonTemplate.Replace(SecurityConstants.SecurityResponseIdPlaceholder, string.Empty));
            action.ContentType.Should().Be("application/json");
        }

        [Fact]
        public async Task RemoteUpdateCanPublishKnownAddressesAfterDisposal()
        {
            var settings = new SecuritySettings(source: null, NullConfigurationTelemetry.Instance);
            var configurationState = new ConfigurationState(settings, NullConfigurationTelemetry.Instance, wafIsNull: false) { AppsecEnabled = true };
            var subscriptions = new Mock<IRcmSubscriptionManager>();
            ISubscription subscription = null;
            subscriptions.Setup(m => m.SubscribeToChanges(It.IsAny<ISubscription>())).Callback<ISubscription>(s => subscription = s);
            var waf = new Mock<IWaf>();
            waf.Setup(w => w.IsKnowAddressesSuported()).Returns(true);
            waf.Setup(w => w.GetKnownAddresses()).Returns([AddressesConstants.RequestUriRaw]);
            waf.Setup(w => w.Update(configurationState)).Returns(UpdateResult.FromSuccess(default, IntPtr.Zero, new IntPtr(1), null, null));
            var security = new AppSec.Security(settings, waf.Object, rcmSubscriptionManager: subscriptions.Object, configurationState: configurationState);
            waf.Setup(w => w.GetKnownAddresses()).Returns(() =>
            {
                // Shutdown can dispose Security after the WAF call but before the callback publishes its addresses.
                security.Dispose();
                return [AddressesConstants.RequestMethod];
            });
            var path = RemoteConfigurationPath.FromPath("datadog/2/ASM/test/config");
            var content = Encoding.UTF8.GetBytes("{}");
            var config = new RemoteConfiguration(path, content, content.Length, new(), 1);

            var result = await subscription.Invoke(new Dictionary<string, List<RemoteConfiguration>> { [RcmProducts.Asm] = [config] }, null);

            result.Should().ContainSingle().Which.Error.Should().BeNull();
            security.AddressEnabled(AddressesConstants.RequestMethod).Should().BeTrue();
            security.AddressEnabled(AddressesConstants.RequestUriRaw).Should().BeFalse();
        }

        [Theory]
        [InlineData(BlockingAction.BlockRequestType, null, 200, "auto", 200, "application/json", SecurityConstants.BlockedJsonTemplate)]
        [InlineData(BlockingAction.BlockRequestType, null, 201, "html", 201, "text/html", SecurityConstants.BlockedHtmlTemplate)]
        [InlineData(BlockingAction.RedirectRequestType, "/toto", 302, null, 302, null, null)]
        [InlineData(BlockingAction.RedirectRequestType, "/blocked?id=[security_response_id]", 302, null, 302, null, null)]
        // if the wrong redirect status code should default to 303
        [InlineData(BlockingAction.RedirectRequestType, "/toto", 404, null, 303, null, null)]
        // if no location default to block request with default template  / 403
        [InlineData(BlockingAction.RedirectRequestType, "", 303, null, 403, "application/json", SecurityConstants.BlockedJsonTemplate)]
        public void CustomActions(string type, string location, int statusCode, string contentType, int expectedStatusCode, string expectedContentType, string expectedContent)
        {
            var target = new AppSec.Security();
            var blockInfo = CreateBlockParameters(location, statusCode, contentType, SecurityResponseId);

            var action = target.GetBlockingAction(["application/json"], type == BlockingAction.BlockRequestType ? blockInfo : null, type == BlockingAction.RedirectRequestType ? blockInfo : null);
            action.StatusCode.Should().Be(expectedStatusCode);

            if (type == BlockingAction.BlockRequestType || string.IsNullOrEmpty(location))
            {
                action.ResponseContent.Should().Contain(SecurityResponseId);
                action.ResponseContent.Should().NotContain(SecurityConstants.SecurityResponseIdPlaceholder);
                action.ResponseContent.Should().Be(expectedContent?.Replace(SecurityConstants.SecurityResponseIdPlaceholder, SecurityResponseId));
            }
            else
            {
                if (location.Contains(SecurityConstants.SecurityResponseIdPlaceholder))
                {
                    action.RedirectLocation.Should().Contain(SecurityResponseId);
                    action.RedirectLocation.Should().Be(location.Replace(SecurityConstants.SecurityResponseIdPlaceholder, SecurityResponseId));
                }
                else
                {
                    action.RedirectLocation.Should().Be(location);
                }
            }

            action.ContentType.Should().Be(expectedContentType);
            action.SecurityResponseId.Should().Be(SecurityResponseId);
        }

        private static Dictionary<string, object> CreateBlockParameters(string location, int statusCode, string contentType, string securityResponseId)
        {
            var parameters = new Dictionary<string, object>
            {
                { "type", contentType },
                { "status_code", statusCode.ToString() },
                { "location", location },
                { "security_response_id", securityResponseId }
            };

            return parameters;
        }
    }
}
