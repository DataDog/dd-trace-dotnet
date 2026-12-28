// <copyright file="WafNativeMethods.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Runtime.InteropServices;

namespace Datadog.Trace.AppSec.Waf.NativeBindings
{
    /// <summary>
    /// The libddwaf exports. The native tracer rewrites these P/Invokes to the libddwaf that ships next to
    /// it, as it does for the other native libraries, so the managed side never locates the library itself.
    /// Without the native tracer (e.g. managed-only unit tests), the default native library probing applies.
    /// </summary>
    /// <remarks>
    /// libddwaf exports are cdecl. The default convention is Winapi, i.e. stdcall on Windows, which would
    /// corrupt the stack on win-x86, so every import spells it out.
    /// </remarks>
    internal static class WafNativeMethods
    {
        internal const string LibraryName = "ddwaf";

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void LogCallback(
            WafLogLevel level,
            string function,
            string file,
            uint line,
            string message,
            ulong messageLength);

        internal enum WafLogLevel
        {
            Trace = 0,
            Debug = 1,
            Info = 2,
            Warn = 3,
            Error = 4,
            Off = 5,
        }

        [DllImport(LibraryName, EntryPoint = "ddwaf_get_version", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr GetVersion();

        [DllImport(LibraryName, EntryPoint = "ddwaf_set_log_cb", CallingConvention = CallingConvention.Cdecl)]
        internal static extern bool SetLogCallback(LogCallback callback, WafLogLevel minLevel);

        [DllImport(LibraryName, EntryPoint = "ddwaf_builder_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr BuilderInit();

        [DllImport(LibraryName, EntryPoint = "ddwaf_builder_add_or_update_config", CallingConvention = CallingConvention.Cdecl)]
        internal static extern bool BuilderAddOrUpdateConfig(IntPtr builder, byte[] path, uint pathLen, ref DdwafObjectStruct config, ref DdwafObjectStruct diagnostics);

        [DllImport(LibraryName, EntryPoint = "ddwaf_builder_remove_config", CallingConvention = CallingConvention.Cdecl)]
        internal static extern bool BuilderRemoveConfig(IntPtr builder, byte[] path, uint pathLen);

        [DllImport(LibraryName, EntryPoint = "ddwaf_builder_build_instance", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr BuilderBuildInstance(IntPtr builder);

        [DllImport(LibraryName, EntryPoint = "ddwaf_builder_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void BuilderDestroy(IntPtr builder);

        [DllImport(LibraryName, EntryPoint = "ddwaf_known_addresses", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr KnownAddresses(IntPtr wafHandle, ref uint size);

        [DllImport(LibraryName, EntryPoint = "ddwaf_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Destroy(IntPtr wafHandle);

        [DllImport(LibraryName, EntryPoint = "ddwaf_context_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ContextInit(IntPtr wafHandle, IntPtr outputAlloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_context_eval", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe WafReturnCode ContextEval(IntPtr context, DdwafObjectStruct* data, IntPtr alloc, ref DdwafObjectStruct result, ulong timeLeftInUs);

        [DllImport(LibraryName, EntryPoint = "ddwaf_context_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ContextDestroy(IntPtr context);

        [DllImport(LibraryName, EntryPoint = "ddwaf_subcontext_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr SubcontextInit(IntPtr context);

        [DllImport(LibraryName, EntryPoint = "ddwaf_subcontext_eval", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe WafReturnCode SubcontextEval(IntPtr subcontext, DdwafObjectStruct* data, IntPtr alloc, ref DdwafObjectStruct result, ulong timeLeftInUs);

        [DllImport(LibraryName, EntryPoint = "ddwaf_subcontext_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SubcontextDestroy(IntPtr subcontext);

        [DllImport(LibraryName, EntryPoint = "ddwaf_get_default_allocator", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr GetDefaultAllocator();

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ObjectDestroy(ref DdwafObjectStruct obj, IntPtr alloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_invalid", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetInvalid(DdwafObjectStruct* obj);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_null", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetNull(DdwafObjectStruct* obj);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_string", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetString(DdwafObjectStruct* obj, byte[] str, uint length, IntPtr alloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_bool", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetBool(DdwafObjectStruct* obj, bool value);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_signed", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetSigned(DdwafObjectStruct* obj, long value);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_unsigned", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetUnsigned(DdwafObjectStruct* obj, ulong value);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_float", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetFloat(DdwafObjectStruct* obj, double value);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_array", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetArray(DdwafObjectStruct* obj, ushort capacity, IntPtr alloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_set_map", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectSetMap(DdwafObjectStruct* obj, ushort capacity, IntPtr alloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_insert", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectInsert(DdwafObjectStruct* array, IntPtr alloc);

        [DllImport(LibraryName, EntryPoint = "ddwaf_object_insert_key", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe DdwafObjectStruct* ObjectInsertKey(DdwafObjectStruct* map, byte[] key, uint length, IntPtr alloc);
    }
}
