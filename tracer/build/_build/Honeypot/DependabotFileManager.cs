// <copyright file="UpdateHoneypot.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodeGenerators;
using GeneratePackageVersions;
using Nuke.Common.IO;
using UpdateVendors;

namespace Honeypot
{
    public static class DependabotFileManager
    {
        public static void UpdateVendors(AbsolutePath honeypotProject)
        {
            var fakeRefs = string.Empty;

            foreach (var dependency in VendoredDependency.All.Where(x => x.IsNuGetPackage))
            {
                fakeRefs += $@"{Environment.NewLine}    <!-- https://www.nuget.org/packages/{dependency.LibraryName}/{dependency.Version} -->";
                fakeRefs += $@"{Environment.NewLine}    <PackageReference Include=""{dependency.LibraryName}"" Version=""{dependency.Version}"" />{Environment.NewLine}";
            }

            var honeypotProjTemplate = GetHoneyPotProjTemplate();
            honeypotProjTemplate = honeypotProjTemplate.Replace("##PACKAGE_REFS##", fakeRefs);

            File.WriteAllText(honeypotProject, honeypotProjTemplate);
        }

        internal static async Task<List<IntegrationMap>> BuildDistinctIntegrationMaps(
            IReadOnlyCollection<AssemblyRange> targets,
            List<PackageVersionGenerator.TestedPackage> testedVersions,
            Func<string, bool> shouldQueryNuGet,
            Dictionary<(string AssemblyName, string PackageName), GeneratePackageVersions.GenerateSupportMatrix.SupportedNuGetPackage> previousSupportedVersions)
        {
            var distinctIntegrations = new List<IntegrationMap>();

            foreach (var assembly in targets.GroupBy(t => t.AssemblyName))
            {
                var maxVersionTarget = assembly.MaxBy(t => t.Maximum);
                distinctIntegrations.Add(
                    await IntegrationMap.Create(
                        name: assembly.Key,
                        integrationId: maxVersionTarget.IntegrationName,
                        assemblyName: assembly.Key,
                        minimumVersion: assembly.Min(t => t.Minimum),
                        maximumVersion: maxVersionTarget.Maximum,
                        testedVersions,
                        shouldQueryNuGet,
                        previousSupportedVersions));
            }

            return distinctIntegrations;
        }

        private static string GetHoneyPotProjTemplate()
        {
            var thisAssembly = typeof(UpdateVendorsTool).Assembly;
            var resourceStream = thisAssembly.GetManifestResourceStream("Honeypot.Datadog.Dependabot.Honeypot.template");
            using var reader = new StreamReader(resourceStream);

            return reader.ReadToEnd();
        }
    }
}
