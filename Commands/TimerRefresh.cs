#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Commands.MC;

internal sealed class TimerRefresh
{
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(5);
    private readonly Lock timerLock = new();
    private DateTime lastFired;
    private int inFlight;

    internal DateTime NextFlipTime { get; set; } = DateTime.UtcNow.AddSeconds(70);

    internal void OnTimer(DateTime firedAt, Action? handlers, Func<Task> updateTimer)
    {
        lock (timerLock)
        {
            // Timer.Change cannot cancel a fallback callback that is already queued.
            var elapsed = firedAt - lastFired;
            if (elapsed >= TimeSpan.Zero && elapsed <= DuplicateWindow)
                return;
            lastFired = firedAt;
            NextFlipTime = firedAt.AddSeconds(70);
        }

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
            lock (timerLock)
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

    internal static TimeSpan DelayUntil(DateTime next, DateTime now, DateTime lastFired)
    {
        var period = TimeSpan.FromMinutes(1);
        while (next - lastFired <= DuplicateWindow)
            next += period;
        if (now - next > period)
            next += period * Math.Ceiling((now - next) / period);
        return next > now ? next - now : TimeSpan.FromMilliseconds(1);
    }
}
