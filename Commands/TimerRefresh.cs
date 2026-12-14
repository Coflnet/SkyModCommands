#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Commands.MC;

internal sealed class TimerRefresh(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(5);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Lock timerLock = new();
    private DateTime lastFired;
    private long? lastTimestamp;
    private int inFlight;

    internal DateTime NextFlipTime { get; set; } = DateTime.UtcNow.AddSeconds(70);

    internal void OnTimer(DateTime firedAt, Action? handlers, Func<Task> updateTimer)
    {
        lock (timerLock)
        {
            // Timer.Change cannot cancel a fallback callback that is already queued.
            var timestamp = clock.GetTimestamp();
            if (lastTimestamp is long previous && clock.GetElapsedTime(previous, timestamp) <= DuplicateWindow)
                return;
            lastTimestamp = timestamp;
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
                changeTimer(DelayUntil(next, clock.GetUtcNow().UtcDateTime, lastFired));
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
        // A clock rollback can leave either the lookup or the last firing on the old timeline.
        var delay = next - now;
        if (delay > period)
            next -= period * (Math.Ceiling(delay / period) - 1);
        while (lastFired <= now && next - lastFired <= DuplicateWindow)
            next += period;
        if (now - next > period)
            next += period * Math.Ceiling((now - next) / period);
        return next > now ? next - now : TimeSpan.FromMilliseconds(1);
    }
}
