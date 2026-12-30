// <copyright file="WindowsJob.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using static ReferenceChain.WindowsChecks;

namespace ReferenceChain;

internal static class WindowsChecks
{
    internal static void Check(bool success)
    {
        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}

/// <summary>Owns the command trees associated with one queue lease.</summary>
public sealed class WindowsJob : IDisposable
{
    private readonly SafeFileHandle job;
    private SafeFileHandle process;
    private uint priorProcesses;

    /// <summary>Creates a kill-on-close job named for the lease before launching any command.</summary>
    public WindowsJob(string id)
    {
        job = CreateJobObject(IntPtr.Zero, Name(id));
        try
        {
            Check(!job.IsInvalid && Marshal.GetLastWin32Error() != 183); // ERROR_ALREADY_EXISTS
            // JobObjectExtendedLimitInformation, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var limits = new Limits { Flags = 0x2000 };
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()));
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static string Name(string id) => @"Global\Datadog.ReferenceChain." + id;

    /// <summary>Vetoes release for a known survivor or inaccessible job. A missing name cannot prove exit.</summary>
    public static bool HasChildren(string id)
    {
        using var existing = OpenJobObject(4 /* JOB_OBJECT_QUERY */, false, Name(id));
        if (existing.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error switch
            {
                2 => false, // ERROR_FILE_NOT_FOUND: the name may disappear during termination.
                5 => true, // ERROR_ACCESS_DENIED: cannot prove that the job is empty.
                _ => throw new Win32Exception(error)
            };
        }

        return Read(existing).Active != 0;
    }

    /// <summary>Returns cumulative accounting. Active is not an exit barrier after forced termination.</summary>
    public Accounting Read() => Read(job);

    private static Accounting Read(SafeFileHandle handle)
    {
        Check(QueryInformationJobObject(handle, 1, out var info, Marshal.SizeOf<Accounting>(), IntPtr.Zero));
        return info;
    }

    /// <summary>Reads the most recently started root's status after it exits.</summary>
    public uint ExitCode()
    {
        Check(GetExitCodeProcess(process, out var code));
        return code;
    }

    /// <summary>Waits only for the root. Check Read().Active before releasing shared work.</summary>
    public bool WaitForRoot(uint milliseconds)
    {
        var result = WaitForSingleObject(process, milliseconds);
        Check(result != uint.MaxValue);
        return result == 0;
    }

    /// <summary>Returns the finished root's UTC timestamp difference for diagnostics only.</summary>
    public TimeSpan RootLifetime()
    {
        Check(GetProcessTimes(process, out var created, out var exited, out _, out _));
        return TimeSpan.FromTicks(exited - created);
    }

    /// <summary>Starts a root directly in this job. Wait for the previous tree to exit before reusing the job.</summary>
    public void Start(string executable, string[] arguments, string directory)
    {
        var command = new StringBuilder(Quote(executable));
        foreach (var argument in arguments ?? [])
        {
            command.Append(' ').Append(Quote(argument));
        }

        var bytes = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Attributes = Marshal.AllocHGlobal(bytes) };
        var initialized = false;
        var handle = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            initialized = InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref bytes);
            Check(initialized);
            Marshal.WriteIntPtr(handle, job.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(startup.Attributes, 0, 0x2000D /* JOB_LIST */, handle, IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            // A paired block reuses its job across naturally completed variants.
            priorProcesses = Read().Processes;
            Check(CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false, 0x80000 /* EXTENDED_STARTUPINFO_PRESENT */,
                                IntPtr.Zero, directory, ref startup, out var child));
            process?.Dispose();
            process = new SafeFileHandle(child.Process, true);
            new SafeFileHandle(child.Thread, true).Dispose();
        }
        finally
        {
            GC.KeepAlive(job);
            if (initialized)
            {
                DeleteProcThreadAttributeList(startup.Attributes);
            }

            Marshal.FreeHGlobal(startup.Attributes);
            Marshal.FreeHGlobal(handle);
        }
    }

    private static string Quote(string value)
    {
        if (value.Contains('\0'))
        {
            throw new ArgumentException("NUL in command");
        }

        return "\"" + Regex.Replace(value, @"(\\*)(""|\z)", m =>
            m.Groups[1].Value + m.Groups[1].Value + (m.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
    }

    private void TerminateAndWait(Accounting before)
    {
        // Pin every identity before TerminateJobObject: the PID list and Active
        // can both be empty while a terminated process is still cancelling I/O.
        var members = new SafeFileHandle[before.Active];
        try
        {
            // JobObjectBasicProcessIdList: two DWORD counts, then pointer-sized IDs.
            var ids = new uint[checked(2 + members.Length * (IntPtr.Size / sizeof(uint)))];
            Check(QueryInformationJobObject(job, 3, ids, checked(ids.Length * sizeof(uint)), IntPtr.Zero));
            if (ids[0] != before.Active || ids[1] != before.Active || before.Processes - priorProcesses != before.Active)
            {
                throw new InvalidOperationException("Incomplete process tree. Manual verification required.");
            }

            for (var i = 0; i < members.Length; i++)
            {
                var pid = ids[2 + i * (IntPtr.Size / sizeof(uint))];
                var member = OpenProcess(0x101000 /* SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
                members[i] = member;
                Check(!member.IsInvalid);
                Check(IsProcessInJob(member, job, out var belongs));
                if (!belongs)
                {
                    throw new InvalidOperationException("Job membership changed. Manual verification required.");
                }
            }

            Check(TerminateJobObject(job, 1));
            var deadline = Environment.TickCount64 + 10000;
            foreach (var member in members)
            {
                var remaining = (uint)Math.Max(0, deadline - Environment.TickCount64);
                var result = WaitForSingleObject(member, remaining);
                Check(result != uint.MaxValue);
                if (result != 0)
                {
                    throw new TimeoutException("Process exit unconfirmed. Manual verification required.");
                }
            }

            // TotalProcesses catches even a short-lived child created after the snapshot.
            var after = Read();
            if (after.Processes != before.Processes || after.Active != 0)
            {
                throw new InvalidOperationException("Job membership changed. Manual verification required.");
            }
        }
        finally
        {
            foreach (var member in members)
            {
                member?.Dispose();
            }
        }
    }

    /// <summary>Close the kill-on-close job even if verification fails. The caller retains the lease on failure.</summary>
    public void Dispose()
    {
        try
        {
            var before = Read();
            if (before.Active != 0)
            {
                TerminateAndWait(before);
            }
            if (process != null && !WaitForRoot(0))
            {
                throw new InvalidOperationException("Root exit unconfirmed. Manual verification required.");
            }
        }
        finally
        {
            process?.Dispose();
            job.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Processes, Active, Terminated;
        public readonly long Cpu => User + Kernel;
    }

    // Only the fields used above are exposed. These are the Windows SDK x64 layouts.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct StartupInfo
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(104)] public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Child
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle OpenJobObject(int access, bool inherit, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, int size, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, [Out] uint[] ids, int size, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool belongs);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint status);
    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr bytes);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, nint key, IntPtr value, nint size, IntPtr old, IntPtr returned);
    [DllImport("kernel32")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string app, StringBuilder command, IntPtr ps, IntPtr ts, bool inherit, int flags,
                                             IntPtr environment, string directory, ref StartupInfo startup, out Child child);
}

/// <summary>Provides local session checks and host samples for one reservation.</summary>
public sealed class WindowsHostObserver
{
    private static readonly int SessionId;
    private uint lastActivity;

    static WindowsHostObserver()
    {
        using var current = Process.GetCurrentProcess();
        SessionId = current.SessionId;
    }

    /// <summary>Checks for the active console desktop before showing or acting on a notice.</summary>
    public static bool Interactive()
    {
        if (!Environment.UserInteractive || SessionId != WTSGetActiveConsoleSessionId())
        {
            return false;
        }

        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            const string expected = "Default";
            Span<char> name = stackalloc char[256];
            return GetUserObjectInformation(desktop, 2, ref name[0], name.Length * sizeof(char), out var bytes) &&
                   bytes == (expected.Length + 1) * sizeof(char) &&
                   MemoryExtensions.Equals(name[..expected.Length], expected, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    /// <summary>
    /// Discard the first result to establish a baseline. Subsequent calls compare
    /// opaque activity markers in memory without reading input events or values.
    /// </summary>
    public bool ActivityChanged()
    {
        var marker = new Activity { Size = 8 };
        Check(GetLastInputInfo(ref marker));
        var changed = marker.Tick != lastActivity;
        lastActivity = marker.Tick;
        return changed;
    }

    /// <summary>Count the entire host, independent of process affinity and CPU quotas.</summary>
    public static uint HostProcessorCount() => GetActiveProcessorCount(ushort.MaxValue /* ALL_PROCESSOR_GROUPS */);

    /// <summary>Samples host counters, power state and memory during cooling and execution.</summary>
    public static Sensors Sample(WindowsJob job)
    {
        // Bracket the CPU read itself, before slower power and memory queries.
        var before = job.Read();
        var cpuStart = AwakeTicks();
        Check(GetSystemTimes(out var idle, out var kernel, out var user));
        var cpuEnd = AwakeTicks();
        var after = job.Read();
        Check(GetSystemPowerStatus(out var power));
        var status = PowerGetActiveScheme(IntPtr.Zero, out var scheme);
        if (status != 0)
        {
            throw new Win32Exception((int)status);
        }
        try
        {
            var memory = new Memory { Size = Marshal.SizeOf<Memory>() };
            Check(GlobalMemoryStatusEx(ref memory));
            return new Sensors(cpuStart, cpuEnd, kernel + user, kernel + user - idle, before.Cpu, after.Cpu, before.Active, power.Line == 1,
                               Marshal.PtrToStructure<Guid>(scheme), memory.Available >> 20);
        }
        finally
        {
            LocalFree(scheme);
        }
    }

    /// <summary>Reads precise monotonic awake time in 100 ns units for sleep checks and minimum durations.</summary>
    public static long AwakeTicks()
    {
        QueryUnbiasedInterruptTimePrecise(out var awake);
        return awake;
    }

    public record Sensors(long CpuStartTick, long CpuEndTick, long Total, long Busy, long CpuBefore, long CpuAfter,
                          uint Active, bool AC, Guid Plan, long FreeMiB);

    [StructLayout(LayoutKind.Sequential)]
    private struct Activity
    {
        public uint Size, Tick;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Memory
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(16)] public long Available;
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct PowerStatus
    {
        [FieldOffset(0)] public byte Line;
    }

    [DllImport("kernel32")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32")]
    private static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr obj, int index, ref char name, int bytes, out int needed);
    [DllImport("user32")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref Activity activity);
    [DllImport("kernel32", SetLastError = true)]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32")]
    private static extern void QueryUnbiasedInterruptTimePrecise(out long awake);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref Memory memory);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out PowerStatus power);
    [DllImport("powrprof")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("kernel32")]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
