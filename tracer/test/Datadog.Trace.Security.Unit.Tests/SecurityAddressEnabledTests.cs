// <copyright file="SecurityAddressEnabledTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Rcm;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.Waf.ReturnTypes.Managed;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.RemoteConfigurationManagement;
using FluentAssertions;
using Moq;
using Xunit;

namespace Datadog.Trace.Security.Unit.Tests;

public class SecurityAddressEnabledTests
{
    private static readonly string[] KnownAddresses =
    [
        AddressesConstants.DBStatement,
        AddressesConstants.FileAccess,
        AddressesConstants.DownstreamUrl,
        AddressesConstants.UserId,
    ];

    public static TheoryData<string> AddressConstants()
    {
        var data = new TheoryData<string>();
        foreach (var address in AllAddresses())
        {
            data.Add(address);
        }

        return data;
    }

    [Theory]
    [InlineData(AddressesConstants.DBStatement, true)]
    [InlineData(AddressesConstants.FileAccess, true)]
    [InlineData(AddressesConstants.DownstreamUrl, true)]
    [InlineData(AddressesConstants.UserId, true)]
    [InlineData(AddressesConstants.ShellInjection, false)]
    [InlineData(AddressesConstants.CommandInjection, false)]
    [InlineData(AddressesConstants.UserLogin, false)]
    [InlineData(AddressesConstants.UserSessionId, false)]
    [InlineData("SERVER.DB.STATEMENT", false)]
    [InlineData("", false)]
    public void GivenKnownAddresses_WhenCheckingAnAddress_ThenItIsEnabledOnlyIfTheWafKnowsIt(string address, bool expected)
    {
        using var security = CreateSecurity(CreateWaf(knownAddressesSupported: true, KnownAddresses));

        security.AddressEnabled(address).Should().Be(expected);
    }

    [Fact]
    public void GivenNoKnownAddresses_WhenCheckingAnAddress_ThenItIsNotEnabled()
    {
        using var security = CreateSecurity(CreateWaf(knownAddressesSupported: true, []));

        security.AddressEnabled(AddressesConstants.DBStatement).Should().BeFalse();
    }

    [Fact]
    public void GivenAWafWithoutKnownAddressesSupport_WhenCheckingAnAddress_ThenItIsEnabled()
    {
        using var security = CreateSecurity(CreateWaf(knownAddressesSupported: false, KnownAddresses));

        security.AddressEnabled(AddressesConstants.ShellInjection).Should().BeTrue();
    }

    [Fact]
    public void GivenNoWaf_WhenCheckingAnAddress_ThenItIsEnabled()
    {
        using var security = CreateSecurity(waf: null, appSecEnabled: false);

        security.AddressEnabled(AddressesConstants.DBStatement).Should().BeTrue();
    }

    [Fact]
    public void GivenADisposedSecurity_WhenCheckingAnAddress_ThenItStillAnswersWithoutThrowing()
    {
        var security = CreateSecurity(CreateWaf(knownAddressesSupported: true, KnownAddresses));
        security.Dispose();

        security.AddressEnabled(AddressesConstants.DBStatement).Should().BeTrue();
        security.AddressEnabled(AddressesConstants.ShellInjection).Should().BeFalse();
    }

    [Fact]
    public async Task GivenSecurityIsDisposedDuringAnRcmUpdate_WhenTheUpdatePublishesAddresses_ThenTheUpdateSucceeds()
    {
        var settings = new SecuritySettings(source: null, NullConfigurationTelemetry.Instance);
        var configurationState = new ConfigurationState(settings, NullConfigurationTelemetry.Instance, wafIsNull: false) { AppsecEnabled = true };
        var subscriptions = new Mock<IRcmSubscriptionManager>();
        ISubscription? subscription = null;
        subscriptions.Setup(m => m.SubscribeToChanges(It.IsAny<ISubscription>())).Callback<ISubscription>(s => subscription = s);
        var waf = new Mock<IWaf>();
        waf.Setup(w => w.IsKnowAddressesSuported()).Returns(true);
        waf.Setup(w => w.GetKnownAddresses()).Returns([AddressesConstants.RequestUriRaw]);
        waf.Setup(w => w.Update(configurationState)).Returns(UpdateResult.FromSuccess(default, IntPtr.Zero, new IntPtr(1), null!, null!));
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

        var result = await subscription!.Invoke(new Dictionary<string, List<RemoteConfiguration>> { [RcmProducts.Asm] = [config] }, null);

        result.Should().ContainSingle().Which.Error.Should().BeNull();
        security.AddressEnabled(AddressesConstants.RequestMethod).Should().BeTrue();
        security.AddressEnabled(AddressesConstants.RequestUriRaw).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(AddressConstants))]
    public void GivenTheWafKnowsOnlyOneAddress_WhenCheckingEveryAddress_ThenOnlyThatOneIsEnabled(string address)
    {
        using var security = CreateSecurity(CreateWaf(knownAddressesSupported: true, [address]));

        security.AddressEnabled(address).Should().BeTrue();
        AllAddresses().Where(other => other != address).Should().OnlyContain(other => !security.AddressEnabled(other));
    }

    private static IEnumerable<string> AllAddresses()
        => typeof(AddressesConstants)
          .GetFields(BindingFlags.Public | BindingFlags.Static)
          // UserBusinessPrefix only builds other addresses, nothing is ever sent under it
          .Where(f => f.IsLiteral && f.Name != nameof(AddressesConstants.UserBusinessPrefix))
          .Select(f => (string)f.GetRawConstantValue()!);

    private static IWaf CreateWaf(bool knownAddressesSupported, string[] knownAddresses)
    {
        var waf = new Mock<IWaf>();
        waf.SetupGet(x => x.Version).Returns("2.0.1");
        waf.Setup(x => x.IsKnowAddressesSuported()).Returns(knownAddressesSupported);
        waf.Setup(x => x.GetKnownAddresses()).Returns(knownAddresses);
        return waf.Object;
    }

    private static AppSec.Security CreateSecurity(IWaf? waf, bool appSecEnabled = true)
    {
        var config = new NameValueCollection { { ConfigurationKeys.AppSec.Enabled, appSecEnabled ? "1" : "0" } };
        var settings = new SecuritySettings(new NameValueConfigurationSource(config), NullConfigurationTelemetry.Instance);

        // a non-null waf stops Security from loading the native library
        return new AppSec.Security(settings, waf, rcmSubscriptionManager: Mock.Of<IRcmSubscriptionManager>());
    }
}
