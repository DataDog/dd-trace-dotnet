// <copyright file="WafTestLibrary.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Datadog.Trace.AppSec.Waf.NativeBindings;

namespace Datadog.Trace.Security.Unit.Tests.Utils;

/// <summary>
/// Points the libddwaf P/Invokes of <see cref="WafNativeMethods"/> at a copy of the library in a given folder.
/// In production the native tracer rewrites them, but managed-only tests and benchmarks run without it.
/// Must be called before anything loads libddwaf.
/// </summary>
internal static class WafTestLibrary
{
#if !NETCOREAPP3_0_OR_GREATER
    private const int RtldNow = 2;
    private const int RtldGlobal = 0x100;
#endif

    private static readonly string FileName =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ddwaf.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libddwaf.dylib"
        : "libddwaf.so";

    private static bool _registered;

    internal static void Register(string directory)
    {
        if (_registered)
        {
            return;
        }

        _registered = true;
        var path = Path.Combine(directory, FileName);
#if NETCOREAPP3_0_OR_GREATER
        NativeLibrary.SetDllImportResolver(
            typeof(WafNativeMethods).Assembly,
            (name, _, _) => name == WafNativeMethods.LibraryName ? NativeLibrary.Load(path) : IntPtr.Zero);
#else
        // Without a resolver, preload the library: a P/Invoke to a library that is already loaded under
        // the same file name binds to it instead of searching for it
        var handle = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? LoadLibrary(path) : dlopen(path, RtldNow | RtldGlobal);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception($"Couldn't load {path}");
        }
#endif
    }

#if !NETCOREAPP3_0_OR_GREATER
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string fileName);

#pragma warning disable SA1300 // Element should begin with upper-case letter
    [DllImport("libdl")]
    private static extern IntPtr dlopen(string fileName, int flags);
#pragma warning restore SA1300
#endif
}
