using System;
using Datadog.Trace;

namespace Samples.VersionConflict_2x_ProcessStart
{
    class Program
    {
        static void Main(string[] args)
        {
            using (var scope = Tracer.Instance.StartActive("Manual"))
            {
                Console.WriteLine($"Datadog.Trace {typeof(Tracer).Assembly.GetName().Version}");
            }
        }
    }
}
