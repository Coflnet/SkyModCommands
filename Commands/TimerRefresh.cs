#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Commands.MC;

internal sealed class TimerRefresh
{
    private long lastFiredTicks;
    private int inFlight;

    internal void OnTimer(DateTime firedAt, Action? handlers, Func<Task> updateTimer)
    {
        Interlocked.Exchange(ref lastFiredTicks, firedAt.Ticks);
        if (firedAt.Minute % 2 == 0)
            _ = updateTimer();

        foreach (Action handler in handlers?.GetInvocationList() ?? [])
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                dev.Logger.Instance.Error(ex, "sending next update");
            }
        }
    }

    internal async Task RefreshTimer(Func<Task<DateTime>> getNext, Action setGauge, Action<TimeSpan> changeTimer,
        Action<DateTime>? onNext = null, TimeSpan? timeout = null)
    {
        setGauge();
        if (Interlocked.Exchange(ref inFlight, 1) != 0)
            return;

        Task<DateTime>? lookup = null;
        try
        {
            lookup = getNext();
            var next = await lookup.WaitAsync(timeout ?? TimeSpan.FromMinutes(1));
            onNext?.Invoke(next);
            var lastFired = new DateTime(Interlocked.Read(ref lastFiredTicks), DateTimeKind.Utc);
            changeTimer(DelayUntil(next, DateTime.UtcNow, lastFired));
        }
        finally
        {
            // The retriever can retry forever. Keep its slot until it actually stops, even after timeout.
            if (lookup == null || lookup.IsCompletedSuccessfully)
                Volatile.Write(ref inFlight, 0);
            else
                _ = lookup.ContinueWith(t =>
                {
                    _ = t.Exception;
                    Volatile.Write(ref inFlight, 0);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    internal static TimeSpan DelayUntil(DateTime next, DateTime now, DateTime lastFired, TimeSpan? step = null)
    {
        // Compare with the actual firing, since the lookup can finish just before the next update.
        var period = step ?? TimeSpan.FromMinutes(1);
        if ((next - lastFired).Duration() <= TimeSpan.FromSeconds(5))
            next += period;
        while (next <= now)
            next += period;
        return next - now;
    }
}
