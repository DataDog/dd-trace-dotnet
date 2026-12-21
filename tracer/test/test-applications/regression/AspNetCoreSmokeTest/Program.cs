using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;

namespace AspNetCoreSmokeTest
{
    public class Program
    {
        public static volatile int ExitCode = 0;
        public static async Task<int> Main(string[] args)
        {
            var profilerNotRequired = Environment.GetEnvironmentVariable("PROFILER_IS_NOT_REQUIRED");

            if (!IsProfilerAttached() &&  profilerNotRequired != "True")
            {
                Console.WriteLine($"Error: Profiler is required and is not loaded. PROFILER_IS_NOT_REQUIRED={profilerNotRequired}.");
                return 1;
            }

            if(Environment.GetEnvironmentVariable("CRASH_APP_ON_STARTUP") == "1")
            {
                throw new BadImageFormatException("Expected");
            }
            
            Console.WriteLine("Process details: ");
            Console.WriteLine($"Framework: {RuntimeInformation.FrameworkDescription}");
            Console.WriteLine($"Process arch: {RuntimeInformation.ProcessArchitecture}");
            Console.WriteLine($"OS arch: {RuntimeInformation.OSArchitecture}");
            Console.WriteLine($"OS description: {RuntimeInformation.OSDescription}");

            if (Environment.GetEnvironmentVariable("CHECK_ARM64_GLIBC217") == "1")
            {
#if NET8_0_OR_GREATER
                CheckArm64Glibc217();
#else
                throw new PlatformNotSupportedException("The ARM64 glibc 2.17 probe requires .NET 8 or later.");
#endif
            }

            await CreateHostBuilder(args).Build().RunAsync();

            var completedPath = Path.Combine(
                Environment.GetEnvironmentVariable("DD_TRACE_LOG_DIRECTORY") ?? ".",
                "completed.txt");

            File.WriteAllText(completedPath, DateTimeOffset.UtcNow.ToString());

#if PUBLISH_TRIMMED
            // this is a hacky way of simply making sure the controller isn't trimmed
            try
            {
                _ = new ValuesController(null).Get();
            }
            catch
            {
                // this will throw, but we don't care
            }
#endif
            return ExitCode;
        }

#if NET8_0_OR_GREATER
        [DllImport("libc", EntryPoint = "gnu_get_libc_version")]
        private static extern IntPtr GetGlibcVersion();

        [DllImport("libdl.so.2", EntryPoint = "dladdr")]
        private static extern int DlAddr(IntPtr address, out DlInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct DlInfo
        {
            public IntPtr FileName;
            public IntPtr FileBase;
            public IntPtr SymbolName;
            public IntPtr SymbolAddress;
        }

        private delegate int Open64(string path, int flags);

        private static void CheckArm64Glibc217()
        {
            var version = Marshal.PtrToStringAnsi(GetGlibcVersion());
            Console.WriteLine($"glibc: {version}");
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64 || version != "2.17")
            {
                throw new PlatformNotSupportedException("Expected ARM64 with glibc 2.17.");
            }

            const string wrapperFileName = "Datadog.Linux.ApiWrapper.x64.so";
            var open = NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "open64");
            if (DlAddr(open, out var info) == 0)
            {
                throw new InvalidOperationException("dladdr failed for open64.");
            }

            var owner = Marshal.PtrToStringAnsi(info.FileName);
            var fullOwner = string.IsNullOrEmpty(owner) ? null : Path.GetFullPath(owner);
            if (fullOwner is null
                || !fullOwner.StartsWith("/opt/datadog/", StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(fullOwner), wrapperFileName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"open64 was resolved to {owner ?? "(unknown)"}, expected /opt/datadog/**/{wrapperFileName}.");
            }

            var fd = Marshal.GetDelegateForFunctionPointer<Open64>(open)("/proc/self/exe", 0); // O_RDONLY
            using var file = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            if (file.IsInvalid || RandomAccess.GetLength(file) == 0)
            {
                throw new IOException("The packaged wrapper could not open /proc/self/exe.");
            }

            Console.WriteLine($"Verified open64 via {owner}");
        }
#endif

#if NETCOREAPP3_0_OR_GREATER
        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureServices(ConfigureServices)
                .ConfigureWebHostDefaults(webBuilder => webBuilder.Configure(Configure));

        private static void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers()
                    .AddApplicationPart(typeof(ValuesController).Assembly);
            services.AddHostedService<Worker>();
        }

        private static void Configure(IApplicationBuilder app)
        {
            app.UseRouting();

            app.UseAuthorization();

            app.UseEndpoints(endpoints => { endpoints.MapControllers(); });
        }
#else
        public static IWebHostBuilder CreateHostBuilder(string[] args) =>
            Microsoft.AspNetCore.WebHost.CreateDefaultBuilder(args)
                     .ConfigureServices(ConfigureServices)
                     .Configure(Configure);

        private static void ConfigureServices(IServiceCollection services)
        {
            services.AddMvc();
            services.AddHostedService<Worker>();
        }

        private static void Configure(IApplicationBuilder app)
        {
            app.UseMvc();
        }
#endif

        private static readonly Type NativeMethodsType = Type.GetType("Datadog.Trace.ClrProfiler.NativeMethods, Datadog.Trace");

        public static bool IsProfilerAttached()
        {
            if(NativeMethodsType is null)
            {
                return false;
            }

            try
            {
                MethodInfo profilerAttachedMethodInfo = NativeMethodsType.GetMethod("IsProfilerAttached");
                return (bool)profilerAttachedMethodInfo.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
            }

            return false;
        }

        public static string GetTracerAssemblyLocation()
        {
            return NativeMethodsType?.Assembly.Location ?? "(none)";
        }
    }
}
