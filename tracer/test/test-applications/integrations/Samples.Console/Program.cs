using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Samples.Console_
{
    internal static class Program
    {
        private const string FileToWatchEnvironmentVariable = "DD_INTERNAL_TEST_FILE_TO_WATCH";
        private const string OtelThreadContextTlsAddressFileEnvironmentVariable = "DD_INTERNAL_TEST_OTEL_THREAD_CONTEXT_TLS_ADDRESS_FILE";

        private static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "test-optimization-shutdown")
            {
                // This regression must control initialization order, before Ready() touches the tracer.
                TestOptimizationShutdown.Run(args[1], args[2]);
                return;
            }

            if (args.Length > 0 && args[0].StartsWith("crash"))
            {
                Ready();

                if (args[0] == "crash-native")
                {
                    NativeCrash();
                }

                Exception exception = args[0] == "crash-datadog"
                    ? new BadImageFormatException("CrashMarkerOuter7F31\nCrashMarkerSecondB942", new Exception("CrashMarkerInnerC258"))
                    : new InvalidOperationException("Expected");

                // Add an indirection to have a BCL type on the callstack, to properly test obfuscation
                void DoCrash()
                {
                    SynchronizationContext.SetSynchronizationContext(new DummySynchronizationContext());
                    IProgress<Exception> progress = new Progress<Exception>(DumpCallstackAndThrow);
                    progress.Report(exception);
                }

                if (args[0].StartsWith("crash-thread"))
                {
                    var thread = new Thread(
                        () =>
                        {
                            if (args[0] == "crash-thread-datadog")
                            {
                                SetCurrentThreadName("DD_thread");
                            }

                            DoCrash();
                        });

                    thread.Start();
                    thread.Join();
                }
                else
                {
                    DoCrash();
                }
            }
            else
            {
                AsyncMain(args).GetAwaiter().GetResult();
            }

            var fileToWatch = Environment.GetEnvironmentVariable(FileToWatchEnvironmentVariable);

            if (fileToWatch != null)
            {
                // Wait for up to 1 minute for the file to be created
                WaitForFile(fileToWatch, TimeSpan.FromMinutes(1));
            }
        }

        private static void SetCurrentThreadName(string name)
        {
#if NETFRAMEWORK
            // .NET Framework doesn't set the thread name at the OS level
            SetThreadDescription(GetCurrentThread(), name);
#else
            Thread.CurrentThread.Name = name;
#endif
        }

        // Can't use a "real" async Main because it messes up the callstack for the crash-report tests
        private static async Task AsyncMain(string[] args)
        {
            // Just to make extra sure that the tracer is loaded, if properly configured
            _ = WebRequest.CreateHttp("http://localhost");
            await Task.Yield();

            Ready();

            if (args.Length > 0)
            {
                Console.WriteLine($"Args: {string.Join(" ", args)}");

                if (string.Equals(args[0], "traces", StringComparison.OrdinalIgnoreCase))
                {
                    var count = int.Parse(args[1]);

                    Console.WriteLine($"Sending {count} spans");

                    for (int i = 0; i < count; i++)
                    {
                        SampleHelpers.CreateScope("test").Dispose();
                    }

                    await SampleHelpers.ForceTracerFlushAsync();
                    return;
                }

                if (string.Equals(args[0], "otel-thread-context", StringComparison.OrdinalIgnoreCase))
                {
                    RunOtelThreadContextScenario();
                    await SampleHelpers.ForceTracerFlushAsync();
                    return;
                }

                if (string.Equals(args[0], "echo", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Ready");
                    Console.WriteLine($"Echo: {Console.ReadLine()}");
                    return;
                }

                if (string.Equals(args[0], "wait", StringComparison.OrdinalIgnoreCase))
                {
                    Thread.Sleep(Timeout.Infinite);
                    return;
                }

                if (args[0].StartsWith("console-ctrl", StringComparison.OrdinalIgnoreCase))
                {
#if NETFRAMEWORK
                    ConsoleCtrlHandlerHelper.RunConsoleCtrlScenario(args[0]);
                    return;
#else
                    throw new NotSupportedException($"'{args[0]}' only applies to .NET Framework, where System.Console.ControlCHooker exists.");
#endif
                }
            }
        }

        private static void RunOtelThreadContextScenario()
        {
            var tlsAddressFile = Environment.GetEnvironmentVariable(OtelThreadContextTlsAddressFileEnvironmentVariable)
                              ?? throw new InvalidOperationException($"{OtelThreadContextTlsAddressFileEnvironmentVariable} is not set.");
            var releaseFile = Environment.GetEnvironmentVariable(FileToWatchEnvironmentVariable)
                           ?? throw new InvalidOperationException($"{FileToWatchEnvironmentVariable} is not set.");

            using (SampleHelpers.CreateScope("otel-thread-context-root"))
            {
                // Decide sampling before activating the child so its record contains the expected trace flags.
                if (!SampleHelpers.GetOrMakeSamplingDecision().HasValue)
                {
                    throw new InvalidOperationException("Could not make a sampling decision for the OTEP thread-context scenario.");
                }

                using (SampleHelpers.CreateScope("otel-thread-context-child"))
                {
                    var tlsAddress = GetOtelThreadContextTlsAddress();
                    if (tlsAddress == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Could not resolve the otel_thread_ctx_v1 TLS symbol.");
                    }

                    if (Marshal.ReadIntPtr(tlsAddress) == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("The otel_thread_ctx_v1 TLS slot does not point to a record.");
                    }

                    // Moving the completed file makes its appearance an atomic ready signal to the test process.
                    var temporaryFile = tlsAddressFile + ".tmp";
                    File.WriteAllText(temporaryFile, tlsAddress.ToInt64().ToString("x", CultureInfo.InvariantCulture));
                    File.Move(temporaryFile, tlsAddressFile);

                    // Stay synchronously blocked on this OS thread with both scopes active while the test
                    // independently reads the TLS slot and record from this process.
                    if (!WaitForFile(releaseFile, TimeSpan.FromMinutes(1)))
                    {
                        throw new TimeoutException("Timed out waiting for the OTEP thread-context test to release the sample.");
                    }
                }
            }
        }

        private static IntPtr GetOtelThreadContextTlsAddress()
        {
            // The profiler loads Datadog.Tracer.Native.so with local visibility, so RTLD_DEFAULT cannot
            // resolve its symbols. Open the already-loaded DSO explicitly, then dlsym returns this
            // calling thread's address for the ELF TLS symbol. Keep the extra reference until process exit
            // so the returned TLS address remains valid while the external test reader inspects it.
            var nativeLibraryType = Type.GetType("Datadog.Trace.AppSec.Waf.NativeBindings.NativeLibrary, Datadog.Trace", throwOnError: true);
            var tryLoad = nativeLibraryType.GetMethod("TryLoad", BindingFlags.NonPublic | BindingFlags.Static);
            var getExport = nativeLibraryType.GetMethod("GetExport", BindingFlags.NonPublic | BindingFlags.Static);
            var profilerPath = Environment.GetEnvironmentVariable("CORECLR_PROFILER_PATH");
            var nativeTracerPath = Path.Combine(Path.GetDirectoryName(profilerPath), "Datadog.Tracer.Native.so");
            var loadArguments = new object[] { nativeTracerPath, null };

            if (tryLoad.Invoke(null, loadArguments) is not true)
            {
                return IntPtr.Zero;
            }

            var handle = (IntPtr)loadArguments[1];
            return (IntPtr)getExport.Invoke(null, new object[] { handle, "otel_thread_ctx_v1" });
        }

        private static bool WaitForFile(string path, TimeSpan timeout)
        {
            var start = DateTime.UtcNow;
            while (!File.Exists(path) && (DateTime.UtcNow - start) < timeout)
            {
                Thread.Sleep(50);
            }

            return File.Exists(path);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DumpCallstackAndThrow(Exception exception)
        {
            var stackTrace = new StackTrace();

            foreach (var frame in stackTrace.GetFrames())
            {
                var method = frame.GetMethod();

                // ClrMD has a different representation of generics
                var declaringType = method.DeclaringType.FullName;
                var methodName = method.Name;

                var symbol =$"{declaringType}.{methodName}";

                // .NET and ClrMD reports generics with a different syntax
                symbol = symbol.Replace("Progress`1", "Progress<System.__Canon>");

                Console.WriteLine($"Frame|{Path.GetFileName(method.Module.Assembly.Location)}!{symbol}");
            }

            Console.WriteLine("Crashing...");
            throw exception;
        }

        private static void Ready()
        {
            Console.WriteLine($"Waiting - PID: {Process.GetCurrentProcess().Id} - Main thread: {GetMainThreadId()} - Profiler attached: {SampleHelpers.IsProfilerAttached()}");
        }

        private static unsafe void NativeCrash()
        {
            var iunknown = CreateCrashReport(0);

            // Get the QueryInterface method
            var vtable = *(IntPtr**)iunknown;
            var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, in Guid, out IntPtr, int>)*vtable;

            // Fetch the ICrashReport interface
            var guid = new Guid("3B3BA8A9-F807-43BF-A3A9-55E369C0C532");
            var result = queryInterface(iunknown, guid, out var crashReport);

            if (result != 0)
            {
                throw new Win32Exception(result, "Failed to get ICrashReport");
            }

            // Get the CrashProcess method
            var crashReportVtable = *(IntPtr**)crashReport;
            var crashProcess = (delegate* unmanaged[Stdcall]<IntPtr, int>)*(crashReportVtable + 11);

            Console.WriteLine("Crashing... (native)");

            // Here comes nothing
            result = crashProcess(crashReport);

            // We're not supposed to be alive :(
            throw new Exception("Failed to fail: " + result);
        }

        private static unsafe IntPtr CreateCrashReport(int pid)
        {
            var nativeLibraryType = Type.GetType("Datadog.Trace.AppSec.Waf.NativeBindings.NativeLibrary, Datadog.Trace", throwOnError: true);
            var tryLoad = nativeLibraryType.GetMethod("TryLoad", BindingFlags.NonPublic | BindingFlags.Static);
            var getExport = nativeLibraryType.GetMethod("GetExport", BindingFlags.NonPublic | BindingFlags.Static);

#if NETFRAMEWORK
            const string profilerPathEnvironmentVariable = "COR_PROFILER_PATH";
#else
            const string profilerPathEnvironmentVariable = "CORECLR_PROFILER_PATH";
#endif

            var folder = Path.GetDirectoryName(Environment.GetEnvironmentVariable(profilerPathEnvironmentVariable));
            var profilerPath = Path.Combine(folder, "Datadog.Profiler.Native" + (Environment.OSVersion.Platform == PlatformID.Win32NT ? ".dll" : ".so"));

            var arguments = new object[] { profilerPath, null };
            tryLoad.Invoke(null, arguments);

            var handle = (IntPtr)arguments[1];

            var createCrashReport = (IntPtr)getExport.Invoke(null, [handle, "CreateCrashReport"]);

            return ((delegate* unmanaged[Stdcall]<int, IntPtr>)createCrashReport)(pid);
        }

#if NETFRAMEWORK
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadDescription(IntPtr hThread, [MarshalAs(UnmanagedType.LPWStr)] string lpThreadDescription);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr GetCurrentThread();
#endif

        private static int GetMainThreadId()
        {
            return Process.GetCurrentProcess().Threads.Cast<ProcessThread>().First().Id;
        }

        private class DummySynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state) => d(state);

            public override void Send(SendOrPostCallback d, object state) => d(state);
        }
    }
}
