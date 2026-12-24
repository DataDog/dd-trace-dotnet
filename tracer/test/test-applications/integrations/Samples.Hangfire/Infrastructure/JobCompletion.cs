using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Samples.Hangfire.Infrastructure;

public sealed class JobResult
{
    public string JobId { get; }
    public bool Succeeded { get; }
    public Exception? Error { get; }

    public JobResult(string jobId, bool succeeded, Exception? error = null)
    {
        JobId = jobId;
        Succeeded = succeeded;
        Error = error;
    }
}

public static class JobCompletion
{
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<JobResult>> _waiters
        = new(StringComparer.Ordinal);

    // The job can complete before the caller registers (the id is only known after Enqueue returns),
    // so whichever side arrives first creates the TCS; a completion is never dropped.
    public static Task<JobResult> Register(string jobId, CancellationToken ct = default)
    {
        var tcs = GetOrAdd(jobId);

        if (ct.CanBeCanceled && !tcs.Task.IsCompleted)
        {
            ct.Register(() => tcs.TrySetCanceled(ct));
        }

        return tcs.Task;
    }

    internal static void TryComplete(string jobId, JobResult result)
    {
        var tcs = GetOrAdd(jobId);
        if (result.Succeeded)
        {
            tcs.TrySetResult(result);
        }
        else if (result.Error is not null)
        {
            tcs.TrySetException(result.Error);
        }
        else
        {
            tcs.TrySetResult(result); // e.g., deleted without an exception
        }
    }

    private static TaskCompletionSource<JobResult> GetOrAdd(string jobId)
        => _waiters.GetOrAdd(jobId, _ => new TaskCompletionSource<JobResult>(TaskCreationOptions.RunContinuationsAsynchronously));
}
