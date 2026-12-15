#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Commands.MC;

internal static class CommandLookup
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    internal static async Task<T> WithTimeout<T>(Func<CancellationToken, Task<T>> lookup, TimeSpan? timeout = null)
    {
        using var deadline = new CancellationTokenSource(timeout ?? DefaultTimeout);
        Task<T>? task = null;
        try
        {
            // Stop waiting even if the client ignores cancellation.
            task = lookup(deadline.Token);
            return await task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException e) when (deadline.IsCancellationRequested)
        {
            if (task != null)
                ObserveLateFault(task);
            throw new TimeoutException("Command lookup timed out", e);
        }
    }

    internal static void ObserveLateFault(Task task)
    {
        _ = task.ContinueWith(static faulted => { _ = faulted.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
