using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Model;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Apply account access after reading PlayerState, including plans cached before a claim or tier change.</summary>
internal sealed class GuideAccess(string userId, bool plus, IReadOnlyDictionary<string, string> owners)
{
    public string OwnMethod { get; } = owners.FirstOrDefault(e => e.Value == userId).Key;
    public bool CanClaim => plus && OwnMethod == null;

    public static async Task<GuideAccess> Load(IMinecraftSocket socket)
    {
        try
        {
            var claims = socket.GetService<IMethodClaims>();
            var owners = await claims.Owners();
            return For(socket, owners);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            throw new CoflnetException("claims_unavailable", "Could not check reserved methods. Please try again in a moment.");
        }
    }

    public static GuideAccess For(IMinecraftSocket socket, IReadOnlyDictionary<string, string> owners)
        => new(socket.sessionLifesycle?.UserId?.Value, GuideGate.HasPremPlus(socket), owners);

    // PlayerState's Upgrades group. Ordinary slot advice (including Kat) and minion setup stay in the base plan.
    public static bool IsUpgrade(string kind) => kind?.ToLowerInvariant() is "upgrade_stat" or "upgrade_modifier" or "task_unlock";

    public bool AllowsMethod(string name) => name == null || !owners.TryGetValue(name, out var owner) || owner == userId;

    // Slim queue entries, preferences and hidden rows carry just the id, without TaskName.
    public bool Allows(string kind, string id)
    {
        if (!plus && IsUpgrade(kind))
            return false;
        if (string.IsNullOrEmpty(id) || owners.Count == 0)
            return true;
        kind = kind?.ToLowerInvariant();
        if (kind is "active_task" or "pet_companion" or "task_unlock" or "upgrade_stat" or "upgrade_modifier")
        {
            var name = id[(id.IndexOf(':') + 1)..];
            if (kind is "upgrade_stat" or "upgrade_modifier")
                return !owners.Any(e => e.Value != userId && name.StartsWith(e.Key + ":", StringComparison.OrdinalIgnoreCase));
            return AllowsMethod(name);
        }
        return true;
    }

    public bool Allows(Recommendation item) => item == null ||
        AllowsMethod(item.TaskName) && Allows(item.Kind, item.Id) && Allows("active_task", item.AttachTo)
        // Unlock comparisons mention the current best method even when the unlock targets a different one.
        && (item.Kind != "task_unlock" || !owners.Any(e => e.Value != userId &&
            item.Summary?.Contains($" from {e.Key}.", StringComparison.OrdinalIgnoreCase) == true));

    public RecommendationPlan Filter(RecommendationPlan plan)
    {
        if (plan == null || plus && owners.Count == 0)
            return plan;
        var active = new[] { plan.ActiveTask }.Concat(plan.ActiveTaskAlternatives ?? [])
            .Where(item => item != null && Allows(item)).ToList();
        return new RecommendationPlan
        {
            ActiveTask = active.FirstOrDefault(),
            ActiveTaskAlternatives = active.Skip(1).ToList(),
            Companions = Allows(plan.ActiveTask) ? plan.Companions?.Where(Allows).ToList() : [],
            Checklist = plan.Checklist?.Where(Allows).ToList(),
            Investments = plan.Investments?.Where(Allows).ToList(),
            Scans = plan.Scans?.Where(Allows).ToList(),
            Suppressed = plan.Suppressed?.Where(s => Allows(s.Kind, s.ItemId)).ToList(),
            ProviderStatus = plan.ProviderStatus?.Where(s => plus || s.Kinds is not { Count: > 0 } || !s.Kinds.All(IsUpgrade)).ToList(),
            NextEventAt = plan.NextEventAt,
            GeneratedAt = plan.GeneratedAt
        };
    }

    public bool Allows(FocusSnapshot snapshot) => snapshot == null || Allows(snapshot.Focus) && snapshot.Queue?.Any(i => !Allows(i)) != true;

    public FocusSnapshot Filter(FocusSnapshot snapshot, RecommendationPlan plan = null)
    {
        if (Allows(snapshot))
            return snapshot;
        var queue = snapshot.Queue?.Where(Allows).ToList() ?? [];
        var replace = !Allows(snapshot.Focus);
        var focus = replace ? queue.FirstOrDefault() : snapshot.Focus;
        if (replace && plan != null)
        {
            // Queue entries only carry previews. Recover the steps from the latest allowed plan.
            var visible = Filter(plan);
            var choices = (visible.Checklist ?? []).Append(visible.ActiveTask).Concat(visible.ActiveTaskAlternatives ?? []);
            focus = choices.FirstOrDefault(i => focus != null && i?.Id == focus.Id && i?.Kind == focus.Kind)
                ?? focus ?? choices.FirstOrDefault(i => i != null);
        }
        return new FocusSnapshot
        {
            Revision = snapshot.Revision, GeneratedAt = snapshot.GeneratedAt,
            Focus = focus, Pinned = !replace && snapshot.Pinned,
            Queue = replace ? queue.Skip(1).ToList() : queue,
            Status = replace ? focus == null ? "idle" : "ok" : snapshot.Status
        };
    }
}

/// <summary>Remove newly reserved methods from open HUDs on every replica, even while a player is idle.</summary>
internal sealed class ClaimListener(IConnectionMultiplexer redis, IMethodClaims claims, ILogger<ClaimListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ChannelMessageQueue channel = null;
        while (channel == null)
        {
            try { channel = await redis.GetSubscriber().SubscribeAsync(RedisChannel.Literal(MethodClaims.Channel)); }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                logger.LogWarning(e, "Could not subscribe to advisor claims, retrying in ten seconds");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
        try
        {
            await foreach (var _ in channel.WithCancellation(stoppingToken))
            {
                try
                {
                    var owners = await claims.Owners();
                    await Task.WhenAll(MinecraftSocket.ActiveGuides.Select(s =>
                        s.SessionInfo.Guide.Refresher.Restrict(GuideAccess.For(s, owners))));
                }
                catch (Exception e) { logger.LogWarning(e, "Could not refresh reserved methods on open advisor displays"); }
            }
        }
        finally { await channel.UnsubscribeAsync(); }
    }
}
