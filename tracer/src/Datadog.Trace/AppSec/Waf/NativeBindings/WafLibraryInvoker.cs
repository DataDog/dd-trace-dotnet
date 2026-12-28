// <copyright file="WafLibraryInvoker.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Runtime.InteropServices;
using System.Text;
using Datadog.Trace.AppSec.Waf.Initialization;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
using static Datadog.Trace.AppSec.Waf.NativeBindings.WafNativeMethods;

namespace Datadog.Trace.AppSec.Waf.NativeBindings
{
    internal sealed class WafLibraryInvoker : IWafLibraryInvoker
    {
        /// <summary>
        /// Lowest libddwaf major version this binding can talk to. libddwaf 2.0 redesigned the C API
        /// (allocators, 16 byte objects, subcontexts), so 1.x is not merely deprecated, it is ABI
        /// incompatible and must be rejected rather than loaded.
        /// </summary>
        private const int MinimumWafMajorVersion = 2;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(WafLibraryInvoker));

        // Kept in a field so the delegate libddwaf calls back into is never collected
        private readonly LogCallback _logCallback;
        private string _version;
        private bool _isKnownAddressesSuported = true;
        private IntPtr _defaultAllocator;

        private WafLibraryInvoker()
        {
            _logCallback = LoggingCallback;
        }

        /// <summary>
        /// Gets the default allocator, used for every object libddwaf allocates on our behalf
        /// (eval results, diagnostics) and for the objects the legacy encoder asks it to build.
        /// Destroying it is a no-op, so it never needs to be released.
        /// </summary>
        internal IntPtr DefaultAllocator
        {
            get
            {
                if (_defaultAllocator == IntPtr.Zero)
                {
                    _defaultAllocator = WafNativeMethods.GetDefaultAllocator();
                }

                return _defaultAllocator;
            }
        }

        /// <summary>
        /// Binds every libddwaf export and checks that the library is a version this binding supports.
        /// The library itself is located by the native tracer, which rewrites the P/Invokes of
        /// <see cref="WafNativeMethods"/> to the libddwaf that ships next to it.
        /// </summary>
        /// <returns>The result of the initialization, with the invoker when it succeeded</returns>
        internal static LibraryInitializationResult Initialize()
        {
            try
            {
                // Resolves the library and every export up front, so a missing or incomplete libddwaf
                // fails here instead of on the first call made while serving a request
                Marshal.PrelinkAll(typeof(WafNativeMethods));
            }
            catch (EntryPointNotFoundException ex)
            {
                Log.Error(ex, "Waf library couldn't initialize properly because of missing methods in native library, please make sure the tracer has been correctly installed and that previous versions are correctly uninstalled.");
                return new LibraryInitializationResult(LibraryInitializationResult.LoadStatus.ExportError);
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                Log.Error(ex, "AppSec could not load libddwaf native library, as a result, AppSec could not start. No security activities will be collected. Please contact support at https://docs.datadoghq.com/help/ for help.");
                return new LibraryInitializationResult(LibraryInitializationResult.LoadStatus.LibraryLoad);
            }

            var wafLibraryInvoker = new WafLibraryInvoker();
            var versionWaf = wafLibraryInvoker.GetVersion();
            if (!IsVersionCompatible(versionWaf))
            {
                Log.Warning("Waf version {WafVersion} is not compatible with tracer version {TracerVersion}", versionWaf, TracerConstants.SemanticVersion);
                return new LibraryInitializationResult(LibraryInitializationResult.LoadStatus.VersionNotCompatible);
            }

            return new LibraryInitializationResult(wafLibraryInvoker);
        }

        /// <summary>
        /// Gets whether a libddwaf version is one this binding can talk to: a major.minor.patch version of
        /// at least <see cref="MinimumWafMajorVersion"/>, as 1.x has an incompatible ABI.
        /// </summary>
        /// <param name="versionWaf">The version libddwaf reports</param>
        /// <returns>Whether the version is supported</returns>
        [TestingAndPrivateOnly]
        internal static bool IsVersionCompatible(string versionWaf)
        {
            var versionWafSplit = versionWaf?.Split('.');
            if (versionWafSplit is not { Length: 3 }
             || !int.TryParseInvariant(versionWafSplit[0], out var wafMajor)
             || !int.TryParseInvariant(versionWafSplit[1], out _))
            {
                Log.Warning("Waf version {WafVersion} has a non expected format", versionWaf);
                return false;
            }

            return wafMajor >= MinimumWafMajorVersion;
        }

        internal void SetupLogging(bool wafDebugEnabled)
        {
            var logLevel = wafDebugEnabled ? WafLogLevel.Debug : WafLogLevel.Info;
            SetLogCallback(_logCallback, logLevel);
        }

        internal string[] GetKnownAddresses(IntPtr wafHandle)
        {
            try
            {
                if (_isKnownAddressesSuported)
                {
                    uint size = 0;
                    var result = KnownAddresses(wafHandle, ref size);

                    if (size > 0)
                    {
                        string[] knownAddresses = new string[size];

                        for (uint i = 0; i < size; i++)
                        {
                            // Calculate the pointer to each string
                            var stringPtr = Marshal.ReadIntPtr(result, (int)i * IntPtr.Size);
                            knownAddresses[i] = Marshal.PtrToStringAnsi(stringPtr);
                        }

                        return knownAddresses;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "Error getting known addresses");
                _isKnownAddressesSuported = false;
            }

            return Array.Empty<string>();
        }

        /// <summary>
        /// Gets whether known addresses can be read. Every supported libddwaf (2.0 or higher) exports
        /// them, so this only turns false after reading them failed.
        /// </summary>
        /// <returns>Whether known addresses can be read</returns>
        internal bool IsKnowAddressesSuported() => _isKnownAddressesSuported;

        internal string GetVersion()
        {
            if (_version == null)
            {
                var ptr = WafNativeMethods.GetVersion();
                _version = Marshal.PtrToStringAnsi(ptr);
            }

            return _version;
        }

        internal IntPtr InitBuilder() => BuilderInit();

        internal bool BuilderAddOrUpdateConfig(IntPtr builder, string path, ref DdwafObjectStruct config, ref DdwafObjectStruct diagnostics)
        {
            var pathBytes = GetConfigPathBytes(path, out var pathLen);
            return WafNativeMethods.BuilderAddOrUpdateConfig(builder, pathBytes, pathLen, ref config, ref diagnostics);
        }

        internal bool BuilderRemoveConfig(IntPtr builder, string path)
        {
            var pathBytes = GetConfigPathBytes(path, out var pathLen);
            return WafNativeMethods.BuilderRemoveConfig(builder, pathBytes, pathLen);
        }

        internal IntPtr BuilderBuildInstance(IntPtr builder) => WafNativeMethods.BuilderBuildInstance(builder);

        /// <summary>
        /// Releases a builder and every configuration it holds. Any WAF instance already built from it
        /// stays valid, as instances own their own copy of the ruleset.
        /// </summary>
        internal void DestroyBuilder(IntPtr builder) => BuilderDestroy(builder);

        /// <summary>
        /// Converts a builder configuration path to the bytes libddwaf expects. The native side takes
        /// the path as a length delimited byte string (<c>std::string_view{path, path_len}</c>), so the
        /// length has to be a byte count: a character count would truncate, or overrun, any path that
        /// isn't pure ASCII. Encoding it ourselves also keeps the bytes identical on every platform,
        /// which matters because paths are compared byte for byte when a configuration is removed.
        /// </summary>
        private static byte[] GetConfigPathBytes(string path, out uint length)
        {
            var bytes = Encoding.UTF8.GetBytes(path);
            length = (uint)bytes.Length;
            return bytes;
        }

        /// <summary>
        /// Creates an evaluation context. The output allocator given here is the one libddwaf uses to
        /// allocate every eval result, so results must be released with the same allocator.
        /// </summary>
        /// <param name="powerwafHandle">the waf handle</param>
        /// <returns>the context handle, or <see cref="IntPtr.Zero"/> on failure</returns>
        internal IntPtr InitContext(IntPtr powerwafHandle) => ContextInit(powerwafHandle, DefaultAllocator);

        /// <summary>
        /// Evaluates persistent data on the context.
        /// WARNING: the data is retained by the context, so it must stay alive until the context is
        /// destroyed. We deliberately pass a null allocator so that libddwaf never frees it: ownership
        /// of the input buffers stays with the encoder, which releases them through IEncodeResult.
        /// </summary>
        /// <param name="context">waf context, can sustain multiple runs, args are cached</param>
        /// <param name="data">these pointers SHOULD remain alive until the context is disposed</param>
        /// <param name="result">Result, allocated with the context's output allocator</param>
        /// <param name="timeLeftInUs">timeout</param>
        /// <returns>Return waf code</returns>
        internal unsafe WafReturnCode ContextEval(IntPtr context, DdwafObjectStruct* data, ref DdwafObjectStruct result, ulong timeLeftInUs)
            => WafNativeMethods.ContextEval(context, data, IntPtr.Zero, ref result, timeLeftInUs);

        internal IntPtr SubcontextInit(IntPtr context) => WafNativeMethods.SubcontextInit(context);

        /// <summary>
        /// Evaluates data on a subcontext, which is how ephemeral data is modelled since libddwaf 2.0.
        /// The same null allocator rule as <see cref="ContextEval"/> applies: the data must outlive the
        /// subcontext and is freed by us, not by libddwaf.
        /// </summary>
        /// <param name="subcontext">waf subcontext</param>
        /// <param name="data">these pointers SHOULD remain alive until the subcontext is destroyed</param>
        /// <param name="result">Result, allocated with the parent context's output allocator</param>
        /// <param name="timeLeftInUs">timeout</param>
        /// <returns>Return waf code</returns>
        internal unsafe WafReturnCode SubcontextEval(IntPtr subcontext, DdwafObjectStruct* data, ref DdwafObjectStruct result, ulong timeLeftInUs)
            => WafNativeMethods.SubcontextEval(subcontext, data, IntPtr.Zero, ref result, timeLeftInUs);

        internal void Destroy(IntPtr wafHandle) => WafNativeMethods.Destroy(wafHandle);

        public void ContextDestroy(IntPtr handle) => WafNativeMethods.ContextDestroy(handle);

        public void SubcontextDestroy(IntPtr handle) => WafNativeMethods.SubcontextDestroy(handle);

        /// <summary>
        /// Releases an object and everything it owns. The allocator must be the one the object was
        /// built with, otherwise the heap is corrupted.
        /// </summary>
        public void ObjectDestroy(ref DdwafObjectStruct input, IntPtr alloc) => WafNativeMethods.ObjectDestroy(ref input, alloc);

        /// <summary>
        /// Releases an object allocated by libddwaf on our behalf (an eval result or diagnostics),
        /// all of which use the default allocator.
        /// </summary>
        public void ObjectDestroy(ref DdwafObjectStruct input) => WafNativeMethods.ObjectDestroy(ref input, DefaultAllocator);

        internal unsafe void ObjectSetInvalid(DdwafObjectStruct* obj) => WafNativeMethods.ObjectSetInvalid(obj);

        internal unsafe void ObjectSetNull(DdwafObjectStruct* obj) => WafNativeMethods.ObjectSetNull(obj);

        /// <summary>
        /// Sets a string value. libddwaf copies the bytes, inlining them in the object itself when
        /// there are 14 or fewer (a small string, which needs no allocation).
        /// </summary>
        /// <param name="obj">the object to write into</param>
        /// <param name="utf8Bytes">the UTF-8 bytes of the string</param>
        /// <param name="length">the number of bytes to copy, which must not exceed <paramref name="utf8Bytes"/></param>
        internal unsafe void ObjectSetString(DdwafObjectStruct* obj, byte[] utf8Bytes, uint length) => WafNativeMethods.ObjectSetString(obj, utf8Bytes, length, DefaultAllocator);

        internal unsafe void ObjectSetBool(DdwafObjectStruct* obj, bool value) => WafNativeMethods.ObjectSetBool(obj, value);

        internal unsafe void ObjectSetSigned(DdwafObjectStruct* obj, long value) => WafNativeMethods.ObjectSetSigned(obj, value);

        internal unsafe void ObjectSetUnsigned(DdwafObjectStruct* obj, ulong value) => WafNativeMethods.ObjectSetUnsigned(obj, value);

        internal unsafe void ObjectSetFloat(DdwafObjectStruct* obj, double value) => WafNativeMethods.ObjectSetFloat(obj, value);

        internal unsafe void ObjectSetArray(DdwafObjectStruct* obj, ushort capacity) => WafNativeMethods.ObjectSetArray(obj, capacity, DefaultAllocator);

        internal unsafe void ObjectSetMap(DdwafObjectStruct* obj, ushort capacity) => WafNativeMethods.ObjectSetMap(obj, capacity, DefaultAllocator);

        /// <summary>
        /// Appends an element to an array and returns a pointer to the (uninitialised) slot to fill in.
        /// </summary>
        /// <returns>the slot to write the value into, or null if the array is full</returns>
        internal unsafe DdwafObjectStruct* ObjectInsert(DdwafObjectStruct* array) => WafNativeMethods.ObjectInsert(array, DefaultAllocator);

        /// <summary>
        /// Adds a key to a map and returns a pointer to the (uninitialised) value slot to fill in.
        /// The key is copied by libddwaf.
        /// </summary>
        /// <returns>the value slot to write into, or null if the map is full</returns>
        internal unsafe DdwafObjectStruct* ObjectInsertKey(DdwafObjectStruct* map, byte[] utf8Key, uint length) => WafNativeMethods.ObjectInsertKey(map, utf8Key, length, DefaultAllocator);

        private static void LoggingCallback(
            WafLogLevel level,
            string function,
            string file,
            uint line,
            string message,
            ulong messageLength)
        {
            var location = $"[{function}]{file}({line})";
            switch (level)
            {
                case WafLogLevel.Trace:
                case WafLogLevel.Debug:
                    Log.Debug("{Level}: {Location}: {Message}", level, location, message);
                    break;
                case WafLogLevel.Info:
                    Log.Information("{Level}: {Location}: {Message}", level, location, message);
                    break;
                case WafLogLevel.Warn:
                    Log.Warning("{Level}: {Location}: {Message}", level, location, message);
                    break;
                case WafLogLevel.Error:
                case WafLogLevel.Off:
                    Log.Error("{Level}: {Location}: {Message}", level, location, message);
                    break;
                default:
                    Log.Error("[Unknown level] {Level}: {Location}: {Message}", level, location, message);
                    break;
            }
        }
    }
}
