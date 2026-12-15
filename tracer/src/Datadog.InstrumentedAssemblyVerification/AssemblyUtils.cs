using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Datadog.InstrumentedAssemblyVerification
{
    internal static class AssemblyUtils
    {
        private const string NetCoreKind = "netcore";
        private const string NetFrameworkKind = "netframework";
        private const string NetStandardKind = "netstandard";

        internal static Assembly LoadAssemblyFromAndLogFailure(string assemblyPath, InstrumentationVerificationLogger logger)
        {
            try
            {
                return Assembly.LoadFrom(assemblyPath);
            }
            catch (BadImageFormatException e) when (e.Message.ToLower().Contains("bad binary signature"))
            {
                logger.Error($"Failed to load {assemblyPath} assembly. {e.Message}{Environment.NewLine}This could indicate that the assembly have some invalid metadata signature");
                throw;
            }
            catch (BadImageFormatException e) when (e.Message.ToLower().Contains("bad il format"))
            {
                logger.Error($"Failed to load output assembly. {e.Message}{Environment.NewLine}This could indicate that the assembly is R2R module, a native host executable or there is an architecture mismatch");
                throw;
            }
            catch (BadImageFormatException e)
            {
                logger.Error($"Failed to load {assemblyPath} assembly. {e.Message}{Environment.NewLine}This could indicate on x64-x86 conflict");
                throw;
            }
        }

        internal static bool IsNetFramework(Assembly assembly)
        {
            string framework = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;

            if (string.IsNullOrEmpty(framework))
            {
                return assembly.GetCustomAttributes<AssemblyMetadataAttribute>().
                                Any(att => att.Key.Equals(".NETFrameworkAssembly", StringComparison.InvariantCultureIgnoreCase)) ||
                assembly.GetReferencedAssemblies().Any(reference => reference.Name == "mscorlib");
            }

            return framework.StartsWith(".NETFramework", StringComparison.InvariantCultureIgnoreCase);
        }

        internal static IEnumerable<string> GetDefaultWindowsGacPaths()
        {
            string environmentVariable = Environment.GetEnvironmentVariable("WINDIR");
            if (environmentVariable != null)
            {
                yield return Path.Combine(environmentVariable, Path.Combine("Microsoft.NET", "assembly"));
                yield return Path.Combine(environmentVariable, "assembly");
                yield return Path.Combine(environmentVariable, "Microsoft.NET");
            }
        }

        internal static string GetProgramFilesPath(bool preferX64 = true)
        {
            if (preferX64)
            {
                return Environment.GetEnvironmentVariable("ProgramW6432");
            }

            return Environment.GetEnvironmentVariable("ProgramFiles(x86)") ??
                   Environment.GetEnvironmentVariable("ProgramFiles");
        }

        internal static Assembly GetAssemblyFromGac(List<string> gacPaths, string assemblyName)
        {
            string[] gacNames = new[] { "GAC_MSIL", "GAC_64", "GAC_32", "GAC", "Framework", "Framework64" };
            string[] prefixes = new[] { "v4.0", string.Empty };

            // It's not a good solution because I'm not considering version and signature, but I'll save it to later
            string gacAssembly = (from gacPath in gacPaths
                                  //from prefix in prefixes
                                  from gacName in gacNames
                                  let gac = Path.Combine(gacPath, gacName)
                                  let assemblyDir = Path.Combine(gac, assemblyName)
                                  where Directory.Exists(assemblyDir)
                                  from directory in Directory.EnumerateDirectories(assemblyDir)
                                  from file in Directory.EnumerateFiles(directory, "*.dll")
                                  where Path.GetFileNameWithoutExtension(file) == assemblyName
                                  select file).FirstOrDefault();

            if (gacAssembly == null)
            {
                gacAssembly = (from gacPath in gacPaths
                               from gacName in gacNames
                               let gac = Path.Combine(gacPath, gacName)
                               where Directory.Exists(gac)
                               from file in Directory.EnumerateFiles(gac, "*.dll", SearchOption.AllDirectories)
                               where Path.GetFileNameWithoutExtension(file) == assemblyName
                               select file).FirstOrDefault();
            }

            if (!string.IsNullOrEmpty(gacAssembly) && File.Exists(gacAssembly))
            {
                return Assembly.LoadFile(gacAssembly);
            }

            return null;
        }

        internal static Assembly GetAssemblyFromNugetFolder(string assemblyName, Version assemblyVersion, bool isNetCore)
        {
            string nugetPackagesFolder = GetNugetGlobalPackagesFolder();
            if (nugetPackagesFolder == null)
            {
                return null;
            }
            
            string assemblyFolder = Path.Combine(nugetPackagesFolder, assemblyName);
            if (Directory.Exists(assemblyFolder) == false)
            {
                return null;
            }

            string versionFolder = SelectNugetVersionFolder(Directory.EnumerateDirectories(assemblyFolder).Select(Path.GetFileName), assemblyVersion);
            if (versionFolder == null)
            {
                return null;
            }

            string libFolder = Path.Combine(assemblyFolder, versionFolder, "lib");
            if (!Directory.Exists(libFolder))
            {
                return null;
            }

            // The assembly loads into this process, so a .NET Core build is only an option when we run on .NET Core
            bool isCoreClr = IsCoreClr();
            // .NET Core 2.x reports 4.0.30319, so cap it at 2.0
            var runtimeVersion = !isCoreClr ? null : Environment.Version.Major == 4 ? new Version(2, 0) : Environment.Version;
            string tfmFolder = SelectNugetLibFolder(Directory.EnumerateDirectories(libFolder).Select(Path.GetFileName), isNetCore && isCoreClr, runtimeVersion);
            if (tfmFolder == null)
            {
                return null;
            }

            string assemblyFile = Path.Combine(libFolder, tfmFolder, assemblyName + ".dll");
            return File.Exists(assemblyFile) ? Assembly.LoadFile(assemblyFile) : null;
        }

        /// <summary>
        /// Pick the package version folder for an assembly version: the highest version with the same major and minor,
        /// else the highest with the same major, else the highest.
        /// </summary>
        internal static string SelectNugetVersionFolder(IEnumerable<string> versionFolderNames, Version assemblyVersion)
        {
            var versions = versionFolderNames
                          .Select(name => (name, version: ParsePackageVersion(name)))
                          .Where(folder => folder.version != null)
                          .OrderByDescending(folder => folder.version)
                          .ThenBy(folder => folder.name.Contains("-")) // a release before its prerelease
                          .ToList();

            return versions.FirstOrDefault(folder => folder.version.Major == assemblyVersion.Major && folder.version.Minor == assemblyVersion.Minor).name ??
                   versions.FirstOrDefault(folder => folder.version.Major == assemblyVersion.Major).name ??
                   versions.FirstOrDefault().name;
        }

        /// <summary>
        /// Pick the lib/&lt;tfm&gt; folder to load an assembly for .NET Core or .NET Framework from:
        /// the highest framework of the same kind (for .NET Core, not above the running runtime), else the highest netstandard
        /// the runtime supports (2.1 needs .NET Core 3.0).
        /// </summary>
        internal static string SelectNugetLibFolder(IEnumerable<string> tfmFolderNames, bool isNetCore, Version runtimeVersion)
        {
            var frameworks = tfmFolderNames
                            .Select(name => (name, framework: ParseTargetFramework(name)))
                            .Where(folder => folder.framework.HasValue)
                            .OrderByDescending(folder => folder.framework.Value.version)
                            .ThenBy(folder => folder.name.Contains("-")) // net8.0 before net8.0-windows
                            .ToList();

            string preferredKind = isNetCore ? NetCoreKind : NetFrameworkKind;
            var runtimeCap = isNetCore && runtimeVersion != null ? new Version(runtimeVersion.Major, runtimeVersion.Minor) : null;
            var netStandardCap = runtimeCap != null && runtimeCap.Major >= 3 ? null : new Version(2, 0);
            return frameworks.FirstOrDefault(folder => folder.framework.Value.kind == preferredKind &&
                                                       (runtimeCap == null || folder.framework.Value.version <= runtimeCap)).name ??
                   frameworks.FirstOrDefault(folder => folder.framework.Value.kind == NetStandardKind &&
                                                       (netStandardCap == null || folder.framework.Value.version <= netStandardCap)).name;
        }

        private static (string kind, Version version)? ParseTargetFramework(string tfm)
        {
            tfm = tfm.ToLowerInvariant();
            int platformIndex = tfm.IndexOf('-');
            if (platformIndex >= 0)
            {
                // net8.0-windows and the net40-client/net40-full profiles can load here, net8.0-android and other platforms can't
                string platform = tfm.Substring(platformIndex + 1);
                if (!platform.StartsWith("windows") && platform != "client" && platform != "full")
                {
                    return null;
                }

                tfm = tfm.Substring(0, platformIndex);
            }

            if (tfm.StartsWith(NetStandardKind))
            {
                return Version.TryParse(tfm.Substring(NetStandardKind.Length), out var version) ? (NetStandardKind, version) : null;
            }

            if (tfm.StartsWith("netcoreapp"))
            {
                return Version.TryParse(tfm.Substring("netcoreapp".Length), out var version) ? (NetCoreKind, version) : null;
            }

            if (!tfm.StartsWith("net"))
            {
                return null;
            }

            string number = tfm.Substring("net".Length);
            if (number.Contains("."))
            {
                // net5.0 and above
                return Version.TryParse(number, out var version) ? (NetCoreKind, version) : null;
            }

            // net48, net462: one digit per version part
            return number.Length >= 2 && number.All(char.IsDigit) ? (NetFrameworkKind, new Version(string.Join(".", number.ToCharArray()))) : null;
        }

        private static Version ParsePackageVersion(string folderName)
        {
            // drop pre-release and build metadata, e.g. 8.0.0-preview.1 or 1.0.0+abc
            int suffixIndex = folderName.IndexOfAny(['-', '+']);
            return Version.TryParse(suffixIndex >= 0 ? folderName.Substring(0, suffixIndex) : folderName, out var version) ? version : null;
        }

        private static string GetNugetGlobalPackagesFolder()
        {
            var nugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (nugetPackages != null)
            {
                return nugetPackages;
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return Environment.ExpandEnvironmentVariables(@"%userprofile%\.nuget\packages");
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || 
                RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return @"~/.nuget/packages";
            }
            return null;
        }

        internal static bool IsCoreClr()
        {
            return RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework") == false;
        }
    }
}
