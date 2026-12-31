// <copyright file="AlpineDetection.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>
#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Datadog.Trace.Tools.Shared.Linux
{
    public static class AlpineDetection
    {
        /// <summary>
        /// Checks whether the current system is Alpine, or an Alpine-based distribution, so uses musl libc.
        /// Callers that are built for a specific runtime identifier should check that first,
        /// as it gives a definitive answer.
        /// </summary>
        /// <returns>True if the current system is Alpine or Alpine-based, false otherwise.</returns>
        public static bool IsAlpine()
        {
            try
            {
                // Standard Alpine images ship this marker file
                if (File.Exists("/etc/alpine-release"))
                {
                    return true;
                }

                // Some Alpine-based images don't ship /etc/alpine-release, e.g. the Alpine variants
                // of Docker Hardened Images, which report ID=dhi and ID_LIKE=alpine instead
                if (File.Exists("/etc/os-release"))
                {
                    return IsAlpineOsRelease(File.ReadAllLines("/etc/os-release"));
                }
            }
            catch
            {
                // ignore errors if we can't read the file
            }

            return false;
        }

        internal static bool IsAlpineOsRelease(IEnumerable<string> osReleaseLines)
        {
            foreach (var line in osReleaseLines)
            {
                if (line.StartsWith("ID=", StringComparison.Ordinal))
                {
                    if (GetValue(line, "ID=") is "alpine")
                    {
                        return true;
                    }
                }
                else if (line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
                {
                    // ID_LIKE is a space-separated list of distribution IDs
                    var ids = GetValue(line, "ID_LIKE=");
                    while (!ids.IsEmpty)
                    {
                        var separator = ids.IndexOf(' ');
                        var id = separator < 0 ? ids : ids.Slice(0, separator);
                        if (id is "alpine")
                        {
                            return true;
                        }

                        ids = separator < 0 ? ReadOnlySpan<char>.Empty : ids.Slice(separator + 1);
                    }
                }
            }

            return false;
        }

        private static ReadOnlySpan<char> GetValue(string line, string prefix)
            => line.AsSpan(prefix.Length).Trim().Trim("\"'".AsSpan());
    }
}
