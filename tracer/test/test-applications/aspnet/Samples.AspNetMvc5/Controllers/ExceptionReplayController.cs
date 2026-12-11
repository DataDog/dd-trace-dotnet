using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Web.Mvc;

namespace Samples.AspNetMvc5.Controllers
{
    // Used by the Exception Replay tests: each action fails two customer frames below it, with the same message every time.
    public class ExceptionReplayController : Controller
    {
        [Route("exception-replay/sync")]
        public ActionResult Sync()
        {
            return Content(SyncOuter("sync"));
        }

        [Route("exception-replay/async")]
        public async Task<ActionResult> Async()
        {
            return Content(await AsyncOuter("async"));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string SyncOuter(string mode)
        {
            return SyncInner(mode + "-outer");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string SyncInner(string mode)
        {
            throw new InvalidOperationException("Exception Replay test failure: " + mode);
        }

        private static async Task<string> AsyncOuter(string mode)
        {
            // Resume on a thread pool thread, away from the thread that began the request.
            await Task.Delay(10).ConfigureAwait(false);
            return await AsyncInner(mode + "-outer").ConfigureAwait(false);
        }

        private static async Task<string> AsyncInner(string mode)
        {
            await Task.Yield();
            throw new InvalidOperationException("Exception Replay test failure: " + mode);
        }
    }
}
