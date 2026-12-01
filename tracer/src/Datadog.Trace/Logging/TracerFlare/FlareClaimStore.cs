// <copyright file="FlareClaimStore.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Datadog.Trace.Logging.TracerFlare;

internal static class FlareClaimStore
{
    private const string SentinelFilePrefix = "dotnet-tracer-sentinel-";
    private const byte Succeeded = 1;
    private const byte Failed = 2;
    private const byte Pending = 3;
    private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(FlareClaimStore));
    private static readonly char[] ClaimIdPathCharacters = ['/', '\\', ':', '\0'];

    public static FileStream? TryToCreateSentinelFile(string logDirectory, string flareRequestId)
    {
        if (GetSentinelPath(logDirectory, flareRequestId) is not { } claimPath || File.Exists(claimPath))
        {
            return null;
        }

        // Use the sentinel prefix so log retention removes interrupted attempts and archives skip them.
        var temporaryPath = Path.Combine(Path.GetDirectoryName(claimPath)!, $"{SentinelFilePrefix}stage-{Path.GetRandomFileName()}.log");
        var staged = false;
        FileStream? pendingClaim = null;
        try
        {
            if (Directory.Exists(claimPath))
            {
                return TryCreateDirectoryClaim(claimPath);
            }

            // Publish an initialized file without replacing a claim from an older tracer.
            pendingClaim = File.Open(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
            staged = true;
            pendingClaim.WriteByte(Pending);
            pendingClaim.Flush();
            if (TryRenameClaim(temporaryPath, claimPath))
            {
                staged = false;
            }
            else if (File.Exists(claimPath))
            {
                return null;
            }
            else if (!TryLinkClaim(temporaryPath, claimPath))
            {
                return TryCreateDirectoryClaim(claimPath);
            }

            var ownedClaim = pendingClaim;
            pendingClaim = null;
            return ownedClaim;
        }
        catch (IOException) when (File.Exists(claimPath))
        {
            // expected, the file already exists
            Log.Information("Sentinel file for config {FlareRequestID} found in {LogDirectory}", flareRequestId, logDirectory);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(logDirectory))
            {
                Log.Warning(error, "Error creating sentinel file for config {FlareRequestID} in {LogDirectory}", flareRequestId, logDirectory);
            }
            else
            {
                Log.Warning(error, "Error creating sentinel file for config {FlareRequestID} in {LogDirectory}: Directory does not exist", flareRequestId, logDirectory);
            }

            return null;
        }
        catch (Exception error)
        {
            Log.Error(error, "Error creating sentinel file for config {FlareRequestID} in {LogDirectory}", flareRequestId, logDirectory);
            return null;
        }
        finally
        {
            try
            {
                pendingClaim?.Dispose();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning(error, "Error closing unpublished sentinel for config {FlareRequestID} in {LogDirectory}", flareRequestId, logDirectory);
            }
            finally
            {
                if (staged)
                {
                    try
                    {
                        File.Delete(temporaryPath);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Log.Debug(error, "Could not remove unpublished sentinel for {FlareRequestID}", flareRequestId);
                    }
                }
            }
        }
    }

    public static void RecordSentinelResult(FileStream sentinel, bool succeeded)
    {
        sentinel.Position = 0;
        sentinel.WriteByte(succeeded ? Succeeded : Failed);
        sentinel.Flush();
    }

    public static async Task<bool?> WaitForSentinelResult(string logDirectory, string flareRequestId, TimeSpan timeout, Task? stopRequested = null)
    {
        if (GetSentinelPath(logDirectory, flareRequestId) is not { } claimPath)
        {
            return null;
        }

        var directoryClaim = Directory.Exists(claimPath);
        using var directory = directoryClaim ? LinuxFlareClaimDirectory.TryOpen(claimPath) : null;
        if (directoryClaim && directory is null)
        {
            return null;
        }

        Stopwatch? waiting = null;
        while (stopRequested?.IsCompleted is not true)
        {
            try
            {
                using var file = directoryClaim
                                     ? directory!.TryOpenReceipt()
                                     : TryOpenFileReceipt(claimPath);
                if (file is null)
                {
                    return null;
                }

                var status = file.ReadByte();
                switch (status)
                {
                    case Succeeded:
                        return true;
                    case Failed:
                        return false;
                    case -1 when !directoryClaim:
                        return true;
                    case -1:
                    case Pending:
                        break;
                    default:
                        return null;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (exception is not IOException || exception is FileNotFoundException || (!directoryClaim && !File.Exists(claimPath)))
                {
                    return null;
                }
            }

            if (waiting is null)
            {
                waiting = Stopwatch.StartNew();
                Log.Debug("Waiting for tracer flare receipt for {FlareRequestId}", flareRequestId);
            }

            if (waiting.Elapsed >= timeout)
            {
                return null;
            }

            var retry = Task.Delay(250);
            await (stopRequested is null ? retry : Task.WhenAny(retry, stopRequested)).ConfigureAwait(false);
        }

        return null;
    }

    internal static void CleanExpiredClaimDirectories(string logDirectory, DateTime cutoff)
    {
        if (!LinuxFlareClaimDirectory.IsSupported)
        {
            return;
        }

        var cutoffSeconds = new DateTimeOffset(cutoff).ToUnixTimeSeconds();
        foreach (var claim in Directory.EnumerateDirectories(logDirectory, $"{SentinelFilePrefix}*.log"))
        {
            using var directory = LinuxFlareClaimDirectory.TryOpen(Path.GetFullPath(claim));
            directory?.CleanIfExpired(cutoffSeconds);
        }
    }

    internal static bool IsClaimFileName(string fileName) => fileName.StartsWith(SentinelFilePrefix, StringComparison.Ordinal);

    private static string? GetSentinelPath(string logDirectory, string flareRequestId)
        => flareRequestId.Length == 0 || flareRequestId.IndexOfAny(ClaimIdPathCharacters) >= 0
               ? null
               : Path.GetFullPath(Path.Combine(logDirectory, $"{SentinelFilePrefix}{flareRequestId}.log"));

    private static FileStream? TryOpenFileReceipt(string claimPath)
    {
        if (LinuxFlareClaimDirectory.IsSupported)
        {
            return LinuxFlareClaimDirectory.TryOpenFileReceipt(claimPath);
        }

        return FrameworkDescription.Instance.IsWindows()
                   ? TryOpenWindowsReceipt(claimPath)
                   : File.Open(claimPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    private static FileStream? TryOpenWindowsReceipt(string claimPath)
    {
        const int MaxWin32PathLength = 260;
        const uint GenericRead = 0x80000000;
        const uint OpenExisting = 3;
        const uint OpenReparsePoint = 0x00200000;
        const uint DiskFile = 1;
        const int FileAttributeTagInformation = 9;
        const int SharingViolation = 32;

        if (claimPath.Length >= MaxWin32PathLength
         && !claimPath.StartsWith(@"\\?\", StringComparison.Ordinal)
         && !claimPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            if (claimPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
#if NETCOREAPP3_1_OR_GREATER
                claimPath = string.Concat(@"\\?\UNC\".AsSpan(), claimPath.AsSpan(2));
#else
                claimPath = @"\\?\UNC\" + claimPath.Substring(2);
#endif
            }
            else
            {
                claimPath = @"\\?\" + claimPath;
            }
        }

        var handle = CreateFileWindows(claimPath, GenericRead, FileShare.ReadWrite, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        var transferred = false;
        try
        {
            if (handle.IsInvalid)
            {
                if (Marshal.GetLastWin32Error() == SharingViolation)
                {
                    throw new IOException("The tracer flare receipt is in use");
                }

                return null;
            }

            // Inspect the same handle we will read so replacing the path cannot bypass this check.
            if (GetFileType(handle) != DiskFile
             || !GetFileInformationByHandleEx(handle, FileAttributeTagInformation, out var info, (uint)Marshal.SizeOf<FileAttributeTagInfo>())
             || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return null;
            }

            var receipt = new FileStream(handle, FileAccess.Read, bufferSize: 1);
            transferred = true;
            return receipt;
        }
        finally
        {
            if (!transferred)
            {
                handle.Dispose();
            }
        }
    }

    private static FileStream? TryCreateDirectoryClaim(string claimPath)
    {
        using var directory = LinuxFlareClaimDirectory.TryOpen(claimPath, create: true);
        return directory?.TryOpenReceipt(create: true);
    }

    private static bool TryRenameClaim(string temporaryPath, string claimPath)
    {
        var framework = FrameworkDescription.Instance;
        if (framework.IsWindows())
        {
            File.Move(temporaryPath, claimPath);
            return true;
        }

        try
        {
            if (framework.OSPlatform == OSPlatformName.MacOS)
            {
                const uint RenameExclusive = 4;
                return RenameMac(temporaryPath, claimPath, RenameExclusive) == 0;
            }

            if (framework.OSPlatform == OSPlatformName.Linux)
            {
                // The libc wrapper is unavailable on some supported Linux runtimes.
                var renameAt2 = framework.ProcessArchitecture switch
                {
                    ProcessArchitecture.X64 => 316,
                    ProcessArchitecture.Arm64 => 276,
                    _ => 0,
                };
                const int CurrentDirectory = -100;
                const uint RenameNoReplace = 1;
                return renameAt2 != 0 && RenameLinux(renameAt2, CurrentDirectory, temporaryPath, CurrentDirectory, claimPath, RenameNoReplace) == 0;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug(exception, "Could not load the operating system's exclusive rename function for tracer flare");
        }

        return false;
    }

    private static bool TryLinkClaim(string temporaryPath, string claimPath)
    {
        try
        {
            return Link(temporaryPath, claimPath) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug(exception, "Could not load the operating system's link function for tracer flare");
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int Link(string existingPath, string newPath);

    [DllImport("libc", EntryPoint = "renamex_np", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int RenameMac(string existingPath, string newPath, uint flags);

    [DllImport("libc", EntryPoint = "syscall", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern nint RenameLinux(nint syscall, nint existingDirectory, string existingPath, nint newDirectory, string newPath, nuint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileWindows(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileAttributeTagInfo information, uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }
}
