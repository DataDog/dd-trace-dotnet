// <copyright file="FrameworkDescription.NetCore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

#if !NETFRAMEWORK
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Datadog.Trace
{
    internal partial class FrameworkDescription
    {
        private const string Unknown = "unknown";
        private static readonly Lazy<FrameworkDescription> _instance = new(Create);

        public static FrameworkDescription Instance => _instance.Value;

        public static FrameworkDescription Create()
        {
            string frameworkName = Unknown;
            string frameworkVersion = Unknown;
            string osPlatform = Unknown;
            string osArchitecture = Unknown;
            string processArchitecture = Unknown;
            string osDescription = Unknown;
            Version? runtimeVersion = null;

            try
            {
                try
                {
                    // RuntimeInformation.FrameworkDescription returns a string like ".NET Framework 4.7.2" or ".NET Core 2.1",
                    // we want to return everything before the last space
                    frameworkVersion = RuntimeInformation.FrameworkDescription;
                    int index = frameworkVersion.LastIndexOf(' ');
                    frameworkName = frameworkVersion.Substring(0, index).Trim();
                }
                catch (Exception e)
                {
                    Log.Error(e, "Error getting framework name from RuntimeInformation");
                }

                if (RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                {
                    osPlatform = Trace.OSPlatformName.Windows;
                }
                else if (RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux))
                {
                    osPlatform = Trace.OSPlatformName.Linux;
                }
                else if (RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
                {
                    osPlatform = Trace.OSPlatformName.MacOS;
                }

                osArchitecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
                GetNetCoreOrNetFrameworkVersion(out runtimeVersion, out frameworkVersion);
#if NET8_0_OR_GREATER
                osDescription = RuntimeInformation.OSDescription;
#else
                osDescription = GetOsDescription() ?? Unknown;
#endif
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error getting framework description.");
            }

#pragma warning disable RS0030 // FrameworkDescription is the cache for Environment.Version
            runtimeVersion ??= Environment.Version;
#pragma warning restore RS0030

            return new FrameworkDescription(
                name: frameworkName,
                productVersion: frameworkVersion,
                osPlatform: osPlatform,
                osArchitecture: osArchitecture,
                processArchitecture: processArchitecture,
                osDescription: osDescription,
                runtimeVersion: runtimeVersion,
                runtimeFileVersion: GetRuntimeFileVersion(RootAssembly, runtimeVersion));
        }

        public bool IsCoreClr()
        {
            return RuntimeVersion.Major >= 5 || Name.IndexOf("core", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void GetNetCoreOrNetFrameworkVersion(out Version version, out string productVersion)
        {
#pragma warning disable RS0030 // FrameworkDescription is the cache for Environment.Version
            version = Environment.Version;
#pragma warning restore RS0030
            if (version.Major == 3 || version.Major >= 5)
            {
                // Environment.Version returns "4.x" in .NET Core 2.x,
                // but it is correct since .NET Core 3.0.0
                productVersion = version.ToString();
                return;
            }

            string? foundVersion = null;
            try
            {
                // try to get product version from assembly path
#if NET5_0_OR_GREATER
                // Can't use RootAssembly.CodeBase in .NET 5+
                var location = RootAssembly.Location;
#else
                var location = RootAssembly.CodeBase;
#endif
                Match match = Regex.Match(
                    location,
                    @"[\\/][^\\/]*microsoft\.netcore\.app[\\/](\d+\.\d+\.\d+[^/]*)[\\/]",
                    RegexOptions.IgnoreCase);

                if (match.Success && match.Groups.Count > 0 && match.Groups[1].Success)
                {
                    foundVersion = match.Groups[1].Value;
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "Error getting .NET Core version from assembly path");
            }

            // if we fail to extract version from assembly path,
            // fall back to the [AssemblyInformationalVersion] or [AssemblyFileVersion]
            foundVersion ??= GetVersionFromAssemblyAttributes();
            if (foundVersion != null)
            {
                productVersion = foundVersion;
                if (Version.TryParse(foundVersion, out var parsedVersion))
                {
                    version = parsedVersion;
                }

                return;
            }

            // at this point, everything else has failed (this is probably the same as [AssemblyFileVersion] above)
            productVersion = version.ToString();
        }

        private static string? GetOsDescription()
        {
            if (RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                return RuntimeInformation.OSDescription;
            }

            // back-ports the .NET 8 implementation of RuntimeInformation.OSDescription
            // for Linux. This gives us a "friendly" distribution name
            // https://github.com/dotnet/runtime/blob/9fe22288c3b78dc681dbb02401c4197609cdb544/src/libraries/System.Private.CoreLib/src/System/Runtime/InteropServices/RuntimeInformation.Unix.cs#L34C32-L34C54
            const string filename = "/etc/os-release";

            if (File.Exists(filename))
            {
                string[] lines;
                try
                {
                    lines = File.ReadAllLines(filename);
                }
                catch
                {
                    return null;
                }

#if NETCOREAPP
                // Parse the NAME, PRETTY_NAME, and VERSION fields.
                // These fields are suitable for presentation to the user.
                ReadOnlySpan<char> prettyName = default, name = default, version = default;
                foreach (string line in lines)
                {
                    ReadOnlySpan<char> lineSpan = line.AsSpan();
                    _ = TryGetFieldValue(lineSpan, "PRETTY_NAME=", ref prettyName) ||
                        TryGetFieldValue(lineSpan, "NAME=", ref name) ||
                        TryGetFieldValue(lineSpan, "VERSION=", ref version);

                    // Prefer "PRETTY_NAME".
                    if (!prettyName.IsEmpty)
                    {
                        return new string(prettyName);
                    }
                }

                // Fall back to "NAME[ VERSION]".
                if (!name.IsEmpty)
                {
                    if (!version.IsEmpty)
                    {
                        return string.Concat(name, " ", version);
                    }

                    return new string(name);
                }
#else
                // Parse the NAME, PRETTY_NAME, and VERSION fields.
                // These fields are suitable for presentation to the user.
                string? prettyName = default, name = default, version = default;
                foreach (string line in lines)
                {
                    _ = TryGetFieldValue(line, "PRETTY_NAME=", ref prettyName) ||
                        TryGetFieldValue(line, "NAME=", ref name) ||
                        TryGetFieldValue(line, "VERSION=", ref version);

                    // Prefer "PRETTY_NAME".
                    if (!string.IsNullOrEmpty(prettyName))
                    {
                        return prettyName;
                    }
                }

                // Fall back to "NAME[ VERSION]".
                if (!string.IsNullOrEmpty(name))
                {
                    if (!string.IsNullOrEmpty(version))
                    {
                        return string.Concat(name, " ", version);
                    }

                    return name;
                }
#endif
            }

            // Fallback to the "default" value
            return RuntimeInformation.OSDescription;

#if NETCOREAPP
            static bool TryGetFieldValue(ReadOnlySpan<char> line, ReadOnlySpan<char> prefix, ref ReadOnlySpan<char> value)
            {
                if (!line.StartsWith(prefix))
                {
                    return false;
                }

                ReadOnlySpan<char> fieldValue = line.Slice(prefix.Length);

                // Remove enclosing quotes.
                if (fieldValue.Length >= 2 &&
                    fieldValue[0] is '"' or '\'' &&
                    fieldValue[0] == fieldValue[^1])
                {
                    fieldValue = fieldValue[1..^1];
                }

                value = fieldValue;
                return true;
            }
#else
            static bool TryGetFieldValue(string line, string prefix, ref string? value)
            {
                if (!line.StartsWithOrdinal(prefix))
                {
                    return false;
                }

                var fieldValue = line.Substring(prefix.Length);

                // Remove enclosing quotes.
                if (fieldValue.Length >= 2 &&
                    fieldValue[0] is '"' or '\'' &&
                    fieldValue[0] == fieldValue[fieldValue.Length - 1])
                {
                    fieldValue = fieldValue.Substring(1, fieldValue.Length - 2);
                }

                value = fieldValue;
                return true;
            }
#endif
        }
    }
}
#endif
