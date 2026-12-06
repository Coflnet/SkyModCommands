using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Tells SkyProxy that a seller's auctions changed, so it reads them again.</summary>
public interface ISellerHints
{
    void Hint(string sellerUuid);
}

/// <summary>Fire and forget hints, at most one per seller and <see cref="MinInterval"/>.</summary>
public class SellerHintService : ISellerHints
{
    public const string HintSource = "#cofl-auction-gone";
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);
    private readonly IBaseApi baseApi;
    private readonly ILogger<SellerHintService> logger;
    private readonly Func<DateTime> clock;
    private readonly ConcurrentDictionary<string, DateTime> lastHint = new();
    private long nextPruneTicks;

    public SellerHintService(IBaseApi baseApi, ILogger<SellerHintService> logger, Func<DateTime> clock = null)
    {
        this.baseApi = baseApi;
        this.logger = logger;
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    public void Hint(string sellerUuid)
    {
        if (string.IsNullOrEmpty(sellerUuid) || !TryReserve(sellerUuid))
            return;
        _ = SendHint(sellerUuid);
    }

    private bool TryReserve(string sellerUuid)
    {
        var now = clock();
        var allowed = false;
        lastHint.AddOrUpdate(sellerUuid, _ => { allowed = true; return now; }, (_, last) =>
        {
            allowed = now - last >= MinInterval;
            return allowed ? now : last;
        });
        PruneWhenDue(now);
        return allowed;
    }

    /// <summary>Drops old entries once per interval, so the map stays as small as the hints of the last minute.</summary>
    private void PruneWhenDue(DateTime now)
    {
        var due = Interlocked.Read(ref nextPruneTicks);
        if (now.Ticks < due || Interlocked.CompareExchange(ref nextPruneTicks, (now + MinInterval).Ticks, due) != due)
            return;
        Prune(now);
    }

    private void Prune(DateTime now)
    {
        foreach (var key in lastHint.Where(e => now - e.Value >= MinInterval).Select(e => e.Key).ToList())
            lastHint.TryRemove(key, out _);
    }

    private async Task SendHint(string sellerUuid)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CallTimeout);
            await baseApi.BaseAhPlayerIdPostAsync(sellerUuid, HintSource, 0, timeout.Token);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not hint skyproxy about seller {seller}", sellerUuid);
        }
    }
}
