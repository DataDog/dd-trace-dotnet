// <copyright file="AppSecAddressEnabledBenchmark.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Datadog.Trace.AppSec;
using Datadog.Trace.AppSec.Rcm;
using Datadog.Trace.AppSec.Waf;
using Datadog.Trace.AppSec.Waf.NativeBindings;
using Datadog.Trace.AppSec.Waf.ReturnTypes.Managed;
using Datadog.Trace.Configuration;
using Datadog.Trace.Configuration.Telemetry;
using Datadog.Trace.RemoteConfigurationManagement;

namespace Benchmarks.Trace.Asm;

[MemoryDiagnoser]
[BenchmarkCategory(Constants.AppSecCategory, Constants.RunOnPrs, Constants.RunOnMaster)]
public class AppSecAddressEnabledBenchmark
{
    private Security _security;

    [GlobalSetup]
    public void GlobalSetup()
    {
        AppSecBenchmarkUtils.SetupDummyAgent();
        _security = AddressEnabledBenchmarkHelper.CreateSecurity();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _security.Dispose();
        AppSecBenchmarkUtils.CleanupDummyAgent();
    }

    [Benchmark(Baseline = true)]
    public bool AddressEnabledHit() => _security.AddressEnabled(AddressesConstants.DBStatement);

    [Benchmark]
    public bool AddressEnabledMiss() => _security.AddressEnabled(AddressesConstants.DownstreamResponseBody);
}

/// <summary>
/// Measures per-call cost of AddressEnabled as reader threads are added. Local use only: not tagged for CI,
/// because multi-threaded timings are too noisy for regression checks.
/// </summary>
[BenchmarkCategory(Constants.AppSecCategory)]
public class AppSecAddressEnabledContentionBenchmark
{
    private const int OpsPerThread = 100_000;

    private Security _security;
    private int _sink;

    [Params(1, 2, 4, 8)]
    public int Threads { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        AppSecBenchmarkUtils.SetupDummyAgent();
        _security = AddressEnabledBenchmarkHelper.CreateSecurity();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _security.Dispose();
        AppSecBenchmarkUtils.CleanupDummyAgent();
    }

    [Benchmark(OperationsPerInvoke = OpsPerThread)]
    public void AddressEnabledHit()
    {
        var security = _security;
        RunOnThreads(() =>
        {
            var hits = 0;
            for (var i = 0; i < OpsPerThread; i++)
            {
                if (security.AddressEnabled(AddressesConstants.DBStatement))
                {
                    hits++;
                }
            }

            return hits;
        });
    }

    private void RunOnThreads(Func<int> work)
    {
        var total = 0;
        Parallel.For(
            0,
            Threads,
            new ParallelOptions { MaxDegreeOfParallelism = Threads },
            _ => Interlocked.Add(ref total, work()));
        _sink = total;
    }
}

internal static class AddressEnabledBenchmarkHelper
{
    internal static Security CreateSecurity()
    {
        var settings = new SecuritySettings(
            new NameValueConfigurationSource(new NameValueCollection { { ConfigurationKeys.AppSec.Enabled, "1" } }),
            NullConfigurationTelemetry.Instance);

        // a non-null IWaf stops Security from loading the native WAF, so this runs on any OS
        var security = new Security(settings, new KnownAddressesWaf(), rcmSubscriptionManager: new RcmSubscriptionManager());
        if (!security.AddressEnabled(AddressesConstants.DBStatement) || security.AddressEnabled(AddressesConstants.DownstreamResponseBody))
        {
            throw new InvalidOperationException("Security did not load the known addresses from the stub WAF");
        }

        return security;
    }
}

internal sealed class KnownAddressesWaf : IWaf
{
    private static readonly string[] KnownAddresses =
    [
        AddressesConstants.RequestUriRaw,
        AddressesConstants.RequestMethod,
        AddressesConstants.RequestQuery,
        AddressesConstants.RequestCookies,
        AddressesConstants.RequestHeaderNoCookies,
        AddressesConstants.RequestBody,
        AddressesConstants.RequestPathParams,
        AddressesConstants.RequestClientIp,
        AddressesConstants.ResponseStatus,
        AddressesConstants.ResponseHeaderNoCookies,
        AddressesConstants.FileAccess,
        AddressesConstants.DBStatement,
        AddressesConstants.DBSystem,
        AddressesConstants.ShellInjection,
        AddressesConstants.CommandInjection,
        AddressesConstants.DownstreamUrl,
        AddressesConstants.UserId,
        AddressesConstants.UserLogin,
        AddressesConstants.UserSessionId,
    ];

    public string Version => "2.0.1";

    public bool Disposed => false;

    public IContext CreateContext(out WafOutcome outcome, bool isRasp = false) => throw new NotSupportedException();

    unsafe WafReturnCode IWaf.ContextEval(IntPtr contextHandle, DdwafObjectStruct* rawData, ref DdwafObjectStruct retNative, ulong timeoutMicroSeconds) => throw new NotSupportedException();

    IntPtr IWaf.SubcontextInit(IntPtr contextHandle) => throw new NotSupportedException();

    unsafe WafReturnCode IWaf.SubcontextEval(IntPtr subcontextHandle, DdwafObjectStruct* rawData, ref DdwafObjectStruct retNative, ulong timeoutMicroSeconds) => throw new NotSupportedException();

    public UpdateResult Update(ConfigurationState configurationStatus) => throw new NotSupportedException();

    public string[] GetKnownAddresses() => KnownAddresses;

    public bool IsKnowAddressesSuported() => true;

    public void Dispose()
    {
    }
}
