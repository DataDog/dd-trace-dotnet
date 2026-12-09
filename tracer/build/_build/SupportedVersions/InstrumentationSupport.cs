// <copyright file="InstrumentationSupport.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Honeypot;
using Newtonsoft.Json;
using static CodeGenerators.CallTargetsGenerator;

namespace SupportedVersions;

/// <summary>
/// The CallTarget inventory, and the declarations that scope it for export.
/// </summary>
internal static class InstrumentationSupport
{
    public static List<AssemblyRange> LoadDefinitions(string buildDirectory)
    {
        var definitions = JsonConvert.DeserializeObject<CallTargetDefinitionSource[]>(File.ReadAllText(Path.Combine(buildDirectory, FileNames.DefinitionsJson)))!;
        var result = new List<AssemblyRange>();
        foreach (var group in definitions.GroupBy(d => (d.IntegrationName, d.AssemblyName)))
        {
            // Combine overlapping method definitions, keeping integration identities
            // and gaps between assembly ranges.
            var first = result.Count;
            foreach (var definition in group.OrderBy(d => d.MinimumVersion))
            {
                var minimum = new Version(definition.MinimumVersion.Major, definition.MinimumVersion.Minor, definition.MinimumVersion.Patch);
                var maximum = new Version(definition.MaximumVersion.Major, definition.MaximumVersion.Minor, definition.MaximumVersion.Patch);
                if (result.Count > first && minimum <= result[^1].Maximum)
                {
                    result[^1] = result[^1] with { Maximum = maximum > result[^1].Maximum ? maximum : result[^1].Maximum };
                }
                else
                {
                    result.Add(new AssemblyRange(group.Key.IntegrationName, group.Key.AssemblyName, minimum, maximum));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Gets why an integration is outside the inventory, or null when it's included.
    /// </summary>
    public static string? GetExclusionReason(string integration) => integration switch
    {
        "HashAlgorithm" or "SymmetricAlgorithm" or "StackTraceLeak" or "Xss" or "Ssrf" => "IAST vulnerability detector",
        "DatadogTraceManual" or "DatadogTraceVersionConflict" or "ServerlessCompat" or "TestPlatformAssemblyResolver" => "internal SDK hook",
        _ => null,
    };

    /// <summary>
    /// Gets why a PackageVersionsGeneratorDefinitions.json matrix provides no coverage, or null
    /// when it does. Every other matrix declares the integration it tests in TestedIntegrationName.
    /// </summary>
    public static string? GetMatrixExclusionReason(string matrix) => matrix switch
    {
        "AwsSdk" => "Samples.AWS.DynamoDBv2 references AWSSDK.DynamoDBv2 at $(ApiVersion), not the queried AWSSDK.Core",
        "OpenFeature" => "the matrix exercises the provider bridge, which the inventory excludes",
        _ => null,
    };

    /// <summary>
    /// Gets the runtimes that define an assembly's instrumented types, or null when packages
    /// provide the assembly. Runtime-provided assemblies are reported under their own name.
    /// </summary>
    public static Runtimes? GetRuntimeProvider(string assembly) => assembly switch
    {
        // On .NET these are facades, and the instrumented types live in other assemblies.
        "System" or "System.Data" or "System.Runtime.Serialization" => Runtimes.NetFramework,
        "System.Messaging" or "System.Runtime.Remoting" or "System.ServiceModel" or "System.Web" => Runtimes.NetFramework,
        "System.Data.Common" or "System.Diagnostics.Process" or "System.Net.Requests" => Runtimes.Net,
        "System.Net.Http" => Runtimes.NetFramework | Runtimes.Net,
        // NuGet packages for ASP.NET Core 2.x, which also runs on .NET Framework, then the shared framework.
        _ when IsAspNetCore(assembly) => Runtimes.NetFramework | Runtimes.Net,
        _ => null,
    };

    /// <summary>
    /// Gets the version of a runtime-provided assembly on a .NET runtime, or null when
    /// it doesn't track the runtime version: before .NET 5, or 3.0 for ASP.NET Core.
    /// </summary>
    public static Version? GetRuntimeAssemblyVersion(string assembly, Version runtime)
        => runtime.Major >= 5 || (runtime.Major == 3 && IsAspNetCore(assembly)) ? new Version(runtime.Major, runtime.Minor, 0) : null;

    /// <summary>
    /// Gets the test classes whose CI runs are evidence for an integration that has no package
    /// version matrix, such as runtime-provided assemblies and packages pinned by a sample.
    /// The matrices for an integration count as evidence too.
    /// </summary>
    public static string[] GetTestClasses(string integration) => integration switch
    {
        "AdoNet" => new[] { "FakeCommandTests" },
        "AspNet" => new[] { "AspNetMvc4Tests", "AspNetMvc5Tests", "AspNetWebApi2Tests", "AspNetWebFormsTests", "OwinIisWebApi2Tests" },
        "AspNetCore" => new[]
        {
            "AspNetCoreMvc21Tests", "AspNetCoreMvc30Tests", "AspNetCoreMvc31Tests", "AspNetCoreMinimalApisTests",
            "AspNetCoreIisMvc21Tests", "AspNetCoreIisMvc30Tests", "AspNetCoreIisMvc31Tests", "AspNetCoreIisMinimalApisTests",
        },
        "AspNetMvc" => new[] { "AspNetMvc4Tests", "AspNetMvc5Tests" },
        "AspNetWebApi2" => new[] { "AspNetWebApi2Tests", "OwinIisWebApi2Tests", "OwinWebApi2Tests" },
        // Hangfire's tests don't consume its matrix, so they run the sample's default version.
        "Hangfire" => new[] { "HangfireTests" },
        "HttpMessageHandler" => new[] { "HttpMessageHandlerTests" },
        "ILogger" => new[] { "ILoggerTests" },
        "Msmq" => new[] { "MsmqTests" },
        "Oracle" => new[] { "OracleTests" },
        "Process" => new[] { "ProcessStartTests", "ProcessStartCommandsCollectionTests" },
        "Remoting" => new[] { "RemotingTests" },
        "Wcf" => new[] { "WcfTests" },
        "WebRequest" => new[] { "WebRequestTests", "WebRequest20Tests" },
        _ => Array.Empty<string>(),
    };

    /// <summary>
    /// Gets whether a package only works on Windows, so that only Windows test runs exercise it.
    /// </summary>
    public static bool IsWindowsOnly(string package) => package is "System.Net.Http.WinHttpHandler";

    public static string[] GetPackages(string assembly)
    {
        if (!IntegrationMap.NugetPackages.TryGetValue(assembly, out var packages))
        {
            throw new InvalidOperationException($"{assembly}: missing assembly-to-package mapping in IntegrationMap.NugetPackages.");
        }

        // Local corrections for the export, without changing the package updater's shared map.
        return assembly switch
        {
            "Datadog.FeatureFlags.OpenFeature" => Array.Empty<string>(),
            "System.Web.Http" => new[] { "Microsoft.AspNet.WebApi.Core" },
            "Oracle.ManagedDataAccess" => packages.Append("Oracle.ManagedDataAccess.Core").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            "Microsoft.VisualStudio.TestPlatform.TestFramework" => packages.Append("MSTest.TestFramework").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            _ => packages,
        };
    }

    public static string GetNonPackageReason(string assembly) => assembly switch
    {
        "Datadog.FeatureFlags.OpenFeature" => "internal SDK bridge",
        "netstandard" => "type-forwarding facade",
        "Oracle.DataAccess" => "externally installed Oracle client",
        "Microsoft.Azure.WebJobs.Script.Grpc" or "Microsoft.Azure.WebJobs.Script.WebHost" => "Azure Functions host assembly",
        "dotnet" or "vstest.console" or "vstest.console.arm64" or "Microsoft.VisualStudio.TraceDataCollector" or "Microsoft.TestPlatform.CrossPlatEngine" => "test/SDK host assembly",
        _ => throw new InvalidOperationException($"{assembly}: empty NuGet mapping needs an explicit scope declaration in InstrumentationSupport."),
    };

    /// <summary>
    /// Gets the runtime that a test target framework runs on, and its version.
    /// </summary>
    public static (Runtimes Runtime, Version Version) GetRuntime(string framework)
    {
        if (framework.StartsWith("net4", StringComparison.Ordinal) && framework.Skip(3).All(char.IsDigit))
        {
            return (Runtimes.NetFramework, Version.Parse(string.Join(".", framework.Skip(3))));
        }

        var suffix = framework.StartsWith("netcoreapp", StringComparison.Ordinal) ? framework.Substring(10)
                   : framework.StartsWith("net", StringComparison.Ordinal) ? framework.Substring(3)
                   : string.Empty;
        return Version.TryParse(suffix, out var version) ? (Runtimes.Net, version) : throw new InvalidOperationException($"Unknown test target framework: {framework}.");
    }

    private static bool IsAspNetCore(string assembly)
        => assembly.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) || assembly == "Microsoft.Extensions.Identity.Core";

    [Flags]
    internal enum Runtimes
    {
        NetFramework = 1,
        Net = 2,
    }

    internal sealed record AssemblyRange(string IntegrationName, string AssemblyName, Version Minimum, Version Maximum)
    {
        /// <summary>
        /// Gets how many leading components of the maximum are fixed: 0 for an
        /// uncapped "*.*.*", 1 for "X.*.*", 2 for "X.Y.*", and 3 for "X.Y.Z".
        /// </summary>
        public int CapPrecision => Maximum switch
        {
            { Major: ushort.MaxValue } => 0,
            { Minor: ushort.MaxValue } => 1,
            { Build: ushort.MaxValue } => 2,
            _ => 3,
        };

        /// <summary>
        /// Gets the lowest version above the maximum, or null when uncapped.
        /// </summary>
        public string? ExclusiveBound => CapPrecision switch
        {
            0 => null,
            1 => $"{Maximum.Major + 1}.0.0",
            2 => $"{Maximum.Major}.{Maximum.Minor + 1}.0",
            _ => $"{Maximum.Major}.{Maximum.Minor}.{Maximum.Build + 1}",
        };

        /// <summary>
        /// Gets the range in assembly versions, for assemblies that have no package releases.
        /// </summary>
        public string AssemblyVersionRange => $"[{Minimum},{ExclusiveBound})";
    }
}
