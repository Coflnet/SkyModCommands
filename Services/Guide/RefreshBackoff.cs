using System;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Exponential backoff after failures: 10 s, doubling, capped at 5 min, reset on success.</summary>
public class RefreshBackoff
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Max = TimeSpan.FromMinutes(5);
    private readonly TimeSpan first;
    private readonly TimeSpan max;
    private DateTime until;

    public RefreshBackoff() : this(First, Max) { }

    public RefreshBackoff(TimeSpan first, TimeSpan max)
    {
        this.first = first;
        this.max = max;
    }

    /// <summary>The wait applied after the last failure; zero after a success.</summary>
    public TimeSpan Current { get; private set; }

    /// <summary>Consecutive failures since the last success.</summary>
    public int Failures { get; private set; }

    public bool IsWaiting(DateTime now) => now < until;

    /// <summary>Starts or doubles the wait and returns it.</summary>
    public TimeSpan Failed(DateTime now)
    {
        Failures++;
        Current = Current == TimeSpan.Zero ? first : TimeSpan.FromTicks(Math.Min(Current.Ticks * 2, max.Ticks));
        until = now + Current;
        return Current;
    }

    public void Succeeded()
    {
        Current = TimeSpan.Zero;
        Failures = 0;
        until = default;
    }
}
