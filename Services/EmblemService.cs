using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Leaderboard.Client.Api;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.FlipTracker.Client.Api;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Achievement = Coflnet.Sky.PlayerState.Client.Model.Achievement;
using FlipFlags = Coflnet.Sky.FlipTracker.Client.Model.FlipFlags;
using IPlayerStateApi = Coflnet.Sky.PlayerState.Client.Api.IPlayerStateApi;
using PastFlip = Coflnet.Sky.FlipTracker.Client.Model.PastFlip;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Mod side access to the achievement state that lives in the player state service (SkyUserState).
/// Reads a players unlocked achievements (to show their emblems) and requests unlocks for actions that
/// happen inside the mod backend (e.g. lowballing).
///
/// Unlocks are sent as an <see cref="UpdateMessage.UpdateKind.Achievement"/> update through the state
/// pipeline (NOT an http call). The pipeline is partitioned by player id, so the message is processed on
/// the exact replica holding the players live state - an http call could hit any of the replicas and the
/// change would be lost to a concurrent save on the owning one.
/// </summary>
public class EmblemService
{
    private readonly IPlayerStateApi playerState;
    private readonly string premiumSlug;
    private readonly string premiumPlusSlug;
    private readonly string preApiSlug;
    private readonly ILogger<EmblemService> logger;
    private readonly ConcurrentDictionary<string, (HashSet<string> set, DateTime at)> cache = new();
    private readonly ConcurrentDictionary<string, ((TimeSpan premium, TimeSpan premiumPlus, int preApiPurchases, bool slotBundle, int slotsPurchased) stats, DateTime at)> purchaseStatsCache = new();
    private SlotProducts slotProductCache;
    private static readonly TimeSpan cacheTtl = TimeSpan.FromMinutes(1);
    private const int purchaseTransactionLimit = 2000;

    public EmblemService(IPlayerStateApi playerState, IConfiguration config, ILogger<EmblemService> logger)
    {
        this.playerState = playerState;
        this.premiumSlug = config["PRODUCTS:PREMIUM"] ?? "premium";
        this.premiumPlusSlug = config["PRODUCTS:PREMIUM_PLUS"] ?? "premium_plus";
        this.preApiSlug = config["PRODUCTS:PRE_API"] ?? "pre_api";
        this.logger = logger;
    }

    /// <summary>
    /// Returns the set of achievement ids the player has unlocked. Cached for a short time per player.
    /// </summary>
    private async Task<HashSet<string>> GetUnlocked(string playerId, bool forceRefresh = false, IMinecraftSocket socket = null)
    {
        if (!forceRefresh && cache.TryGetValue(playerId, out var cached) && cached.at + cacheTtl > DateTime.UtcNow)
            return cached.set;
        try
        {
            var achievements = await playerState.PlayerStatePlayerIdAchievementsGetAsync(playerId);
            var set = achievements.Select(a => a.ToString()).ToHashSet();
            if (socket != null && !set.Contains(nameof(Achievement.DiamondHands)) && Guid.TryParse(playerId, out var uuid) && uuid != Guid.Empty)
                await CheckDiamondHands(socket, uuid, set);
            cache[playerId] = (set, DateTime.UtcNow);
            return set;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load unlocked achievements for {player}", playerId);
            // fall back to whatever we had cached, otherwise empty - never break the calling command
            if (cache.TryGetValue(playerId, out var fallback))
                return fallback.set;
            return new HashSet<string>();
        }
    }

    private async Task CheckDiamondHands(IMinecraftSocket socket, Guid player, HashSet<string> unlocked)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var now = DateTime.UtcNow;
            var flips = await socket.GetService<ITrackerApi>().GetFlipsOfPlayerAsync(player, now.AddDays(-30), now, false, 0, timeout.Token);
            if (AwardDiamondHands(socket.GetService<IStateUpdateService>(), player, flips))
                unlocked.Add(nameof(Achievement.DiamondHands));
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not check auction history for {player}", player);
        }
    }

    internal static bool AwardDiamondHands(IStateUpdateService updates, Guid player, IEnumerable<PastFlip> flips)
    {
        if (player == Guid.Empty || !flips.Any(f => f?.Flipper == player && f.Flags == FlipFlags.None && f.Profit > 0
            && f.PurchaseCost > 0 && f.SellPrice > 0 && f.PurchaseAuctionId != Guid.Empty && f.SellAuctionId != Guid.Empty
            && f.PurchaseTime != default && f.SellTime - f.PurchaseTime >= TimeSpan.FromDays(7)))
            return false;
        Unlock(updates, player.ToString("N"), Achievement.DiamondHands);
        return true;
    }

    internal static async Task AwardChampions(IScoresApi scores, IStateUpdateService updates, DateTime now, CancellationToken token)
    {
        var previousWeek = now.RoundDown(TimeSpan.FromDays(7)).AddDays(-7);
        var leaders = await scores.GetLeaderboardAsync($"sky-flippers-{previousWeek:yyyy-MM-dd}", 0, 10, 0, token);
        foreach (var leader in leaders.Take(10))
            if (Guid.TryParse(leader.UserId, out var uuid) && uuid != Guid.Empty)
                Unlock(updates, uuid.ToString("N"), Achievement.Champion);
    }

    private static void Unlock(IStateUpdateService updates, string playerId, Achievement achievement)
        => updates.Produce(playerId, new UpdateMessage
        {
            Kind = UpdateMessage.UpdateKind.Achievement,
            AchievementId = achievement.ToString(),
            ReceivedAt = DateTime.UtcNow
        });

    /// <summary>
    /// Requests an achievement unlock for the player behind the socket and, if we believe it is new,
    /// tells them about it and auto-equips the emblem when they don't have one shown yet.
    /// Safe to call on every action - once the achievement is known unlocked it is a cheap no-op.
    /// </summary>
    public async Task TriggerUnlock(IMinecraftSocket socket, Achievement achievement)
    {
        var achievementId = achievement.ToString();
        try
        {
            var playerId = socket.SessionInfo.McUuid;
            if (string.IsNullOrEmpty(playerId))
                return;
            var known = await GetUnlocked(playerId);
            if (known.Contains(achievementId))
                return; // already unlocked, nothing to do

            Unlock(socket.GetService<IStateUpdateService>(), playerId, achievement);
            cache[playerId] = (new HashSet<string>(known) { achievementId }, DateTime.UtcNow);

            var emblem = Emblems.GetById(achievementId);
            if (emblem == null)
                return;
            socket.Dialog(db => db
                .MsgLine($"{McColorCodes.GOLD}{McColorCodes.BOLD}Emblem unlocked! {emblem.Symbol} {McColorCodes.YELLOW}{emblem.Name}", null, emblem.Description)
                .CoflCommand<EmblemCommand>($"{McColorCodes.GRAY}[Click to view and equip your emblems]", "", "Open the emblem menu"));
            // auto-equip if the user has none shown yet
            if (socket.AccountInfo != null && string.IsNullOrEmpty(socket.AccountInfo.Emblem))
            {
                socket.AccountInfo.Emblem = emblem.Symbol;
                await socket.sessionLifesycle.AccountInfo.Update();
                socket.Dialog(db => db.MsgLine($"{McColorCodes.GRAY}It now shows in front of your chat messages. Change it with {McColorCodes.AQUA}/cofl emblem"));
            }
        }
        catch (Exception e)
        {
            socket.Error(e, "unlocking achievement " + achievementId);
        }
    }

    /// <summary>
    /// The account-age emblems and the minimum account age each one needs. Unlike the achievement backed
    /// emblems these are not "unlocked" by anyone at a point in time - they are derived on the fly from the
    /// account creation date, so a player simply has them once their account is old enough. One year is
    /// approximated as 365 days; a day or two of drift doesn't matter for a loyalty badge.
    /// </summary>
    private static readonly (TimeSpan minAge, string emblemId)[] ageEmblems =
    {
        (TimeSpan.FromDays(365 * 1), Emblems.OneYearVeteran),
        (TimeSpan.FromDays(365 * 3), Emblems.ThreeYearVeteran),
        (TimeSpan.FromDays(365 * 5), Emblems.FiveYearVeteran),
    };

    private static readonly (TimeSpan minTime, string emblemId)[] premiumTimeEmblems =
    {
        (TimeSpan.FromDays(180), Emblems.PremiumSixMonths),
        (TimeSpan.FromDays(365), Emblems.PremiumOneYear),
        (TimeSpan.FromDays(365 * 2), Emblems.PremiumTwoYears),
        (TimeSpan.FromDays(365 * 3), Emblems.PremiumThreeYears),
    };

    private static readonly (TimeSpan minTime, string emblemId)[] premiumPlusTimeEmblems =
    {
        (TimeSpan.FromDays(180), Emblems.PremiumPlusSixMonths),
        (TimeSpan.FromDays(365), Emblems.PremiumPlusOneYear),
        (TimeSpan.FromDays(365 * 2), Emblems.PremiumPlusTwoYears),
        (TimeSpan.FromDays(365 * 3), Emblems.PremiumPlusThreeYears),
    };

    private static readonly (int minPurchases, string emblemId)[] preApiPurchaseEmblems =
    {
        (1, Emblems.PreApiOnePurchase),
        (5, Emblems.PreApiFivePurchases),
        (10, Emblems.PreApiTenPurchases),
        (20, Emblems.PreApiTwentyPurchases),
    };

    private static readonly (int minSlots, string emblemId)[] slotPurchaseEmblems =
    {
        (5, Emblems.SlotsFive),
        (10, Emblems.SlotsTen),
        (20, Emblems.SlotsTwenty),
        (50, Emblems.SlotsFifty),
    };

    /// <summary>
    /// The unlocked emblem ids for the player behind the socket: the achievement backed ones from the state
    /// service, plus the derived emblems the account currently qualifies for through account age, purchase
    /// history, tier slot purchases, or moderator status. This is the set the emblem command lists and validates equips against.
    /// </summary>
    public async Task<HashSet<string>> GetUnlockedForSocket(MinecraftSocket socket, string equipping = null)
    {
        var checkSales = equipping is null or nameof(Achievement.DiamondHands);
        var unlockedTask = GetUnlocked(socket.SessionInfo.McUuid, equipping != null, checkSales ? socket : null);
        // purchases belong to the payments user id the licenses command buys with (see MinecraftSocket.UserId),
        // the database user is only needed for the account age
        var userId = socket.sessionLifesycle?.UserId?.Value ?? socket.AccountInfo?.UserId;
        var purchaseStatsTask = userId == null ? null : GetPurchaseStats(socket, userId);
        var userTask = Task.Run(() =>
        {
            return int.TryParse(socket.AccountInfo?.UserId, out var id)
                && UserService.Instance.TryGetUserById(id, out var user) ? user : null;
        });
        var user = await userTask;
        var set = new HashSet<string>(await unlockedTask);
        if (socket.GetService<ModeratorService>().IsModerator(socket))
            set.Add(Emblems.Moderator);
        if (user != null)
        {
            var age = DateTime.UtcNow - user.CreatedAt;
            foreach (var (minAge, emblemId) in ageEmblems)
                if (age >= minAge)
                    set.Add(emblemId);
        }
        if (purchaseStatsTask != null)
        {
            var purchaseStats = await purchaseStatsTask;
            AddPremiumTimeEmblems(set, purchaseStats.premium, purchaseStats.premiumPlus);
            AddPreApiPurchaseEmblems(set, purchaseStats.preApiPurchases);
            if (purchaseStats.slotBundle)
                set.Add(Emblems.SlotBundle);
            AddMilestoneEmblems(set, slotPurchaseEmblems, purchaseStats.slotsPurchased);
        }
        return set;
    }

    /// <summary>
    /// <see cref="GetPurchaseStats(MinecraftSocket, string)"/> for an already resolved account.
    /// </summary>
    internal Task<(TimeSpan premium, TimeSpan premiumPlus, int preApiPurchases, bool slotBundle, int slotsPurchased)> GetPurchaseStats(MinecraftSocket socket, GoogleUser user)
    {
        return GetPurchaseStats(socket, user.Id.ToString());
    }

    /// <summary>
    /// Accumulated Premium and Premium+ time, the number of Pre API purchases, whether a tier slot bundle
    /// was bought and how many tier slots were bought in total. Tier slot packages count with their own tier, duration and slot count
    /// (a bundle contains several slots); every other product is recognised by its slug.
    /// </summary>
    private async Task<(TimeSpan premium, TimeSpan premiumPlus, int preApiPurchases, bool slotBundle, int slotsPurchased)> GetPurchaseStats(MinecraftSocket socket, string userId)
    {
        if (purchaseStatsCache.TryGetValue(userId, out var cached) && cached.at + cacheTtl > DateTime.UtcNow)
            return cached.stats;

        try
        {
            var transactions = await socket.GetService<ITransactionApi>()
                .TransactionUUserIdGetAsync(userId, 0, purchaseTransactionLimit);
            var slotProducts = await GetSlotProducts(socket);
            var historyCapped = transactions.Count >= purchaseTransactionLimit;
            var premium = historyCapped ? TimeSpan.MaxValue : TimeSpan.Zero;
            var premiumPlus = historyCapped ? TimeSpan.MaxValue : TimeSpan.Zero;
            var preApiPurchases = 0;
            var slotBundle = false;
            var slotsPurchased = 0;
            foreach (var purchases in transactions.GroupBy(t => t.ProductId ?? string.Empty))
            {
                var slotProduct = slotProducts.GetValueOrDefault(purchases.Key);
                preApiPurchases += CountPreApiPurchases(purchases, slotProduct);
                slotBundle |= slotProduct?.SlotCount > 1;
                slotsPurchased += slotProduct == null ? 0 : (int)CountSlots(purchases, slotProduct);
                if (historyCapped)
                    continue; // durations are already at their speculative maximum
                var (duration, isPremiumPlus) = slotProduct == null
                    ? await GetProductDuration(socket, purchases)
                    : GetSlotDuration(purchases, slotProduct);
                premium += duration;
                if (isPremiumPlus)
                    premiumPlus += duration;
            }
            var result = (premium, premiumPlus, preApiPurchases, slotBundle, slotsPurchased);
            purchaseStatsCache[userId] = (result, DateTime.UtcNow);
            return result;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load emblem purchase stats for {user}", userId);
            if (purchaseStatsCache.TryGetValue(userId, out var fallback))
                return fallback.stats;
            return default;
        }
    }

    private int CountPreApiPurchases(IGrouping<string, ExternalTransaction> purchases, PurchaseableProduct slotProduct)
    {
        if (slotProduct != null)
            return IsTier(slotProduct, preApiSlug) ? (int)CountSlots(purchases, slotProduct) : 0;
        return purchases.Key.StartsWith(preApiSlug, StringComparison.Ordinal) ? purchases.Count() : 0;
    }

    private (TimeSpan duration, bool premiumPlus) GetSlotDuration(IGrouping<string, ExternalTransaction> purchases, PurchaseableProduct slotProduct)
    {
        var isPremiumPlus = IsTier(slotProduct, premiumPlusSlug);
        if (!isPremiumPlus && !IsTier(slotProduct, premiumSlug))
            return (TimeSpan.Zero, false);
        return (TimeSpan.FromSeconds(slotProduct.OwnershipSeconds) * CountSlots(purchases, slotProduct), isPremiumPlus);
    }

    private async Task<(TimeSpan duration, bool premiumPlus)> GetProductDuration(MinecraftSocket socket, IGrouping<string, ExternalTransaction> purchases)
    {
        var (duration, isPremiumPlus) = GetPremiumDuration(purchases.Key);
        if (duration == TimeSpan.Zero)
            return (TimeSpan.Zero, false);
        var unitCost = purchases.Any(t => t.Amount < 0) ? await GetUnitCost(socket, purchases.Key) : 0;
        return (duration * CountUnits(purchases, unitCost), isPremiumPlus);
    }

    private async Task<double> GetUnitCost(MinecraftSocket socket, string productSlug)
    {
        try
        {
            var product = await socket.GetService<IProductsApi>().ProductsPProductSlugGetAsync(productSlug);
            return product?.Cost ?? 0;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load emblem product price for {product}", productSlug);
            return 0;
        }
    }

    /// <summary>
    /// History has no quantity or applied discount. Count full-price units conservatively,
    /// retaining one unit for discounted/free purchases or unavailable product prices.
    /// </summary>
    private static double CountUnits(IEnumerable<ExternalTransaction> purchases, double unitCost)
    {
        return purchases.Sum(t => unitCost > 0 ? Math.Max(1, Math.Floor(-t.Amount / unitCost)) : 1);
    }

    private static double CountSlots(IGrouping<string, ExternalTransaction> purchases, PurchaseableProduct slotProduct)
    {
        return CountUnits(purchases, slotProduct.Cost) * Math.Max(1, slotProduct.SlotCount);
    }

    private static bool IsTier(PurchaseableProduct slotProduct, string slug)
    {
        return string.Equals(slotProduct.SlotTier, slug, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The purchasable tier slot packages by slug. They are the same for everyone, so they are cached once.
    /// </summary>
    private async Task<Dictionary<string, PurchaseableProduct>> GetSlotProducts(MinecraftSocket socket)
    {
        var cached = slotProductCache;
        if (cached != null && cached.At + cacheTtl > DateTime.UtcNow)
            return cached.BySlug;
        try
        {
            var products = await socket.GetService<ITierSlotsApi>().ApiTierSlotsProductsGetAsync();
            var bySlug = products.Where(p => p.Slug != null).GroupBy(p => p.Slug).ToDictionary(g => g.Key, g => g.First());
            slotProductCache = new SlotProducts(bySlug, DateTime.UtcNow);
            return bySlug;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not load tier slot products for emblems");
            return cached?.BySlug ?? new Dictionary<string, PurchaseableProduct>();
        }
    }

    private (TimeSpan duration, bool premiumPlus) GetPremiumDuration(string productSlug)
    {
        if (productSlug?.StartsWith("l_prem_plus", StringComparison.Ordinal) == true)
            return (GetDuration(productSlug, "l_prem_plus", TimeSpan.FromSeconds(2430000)), true);
        if (productSlug?.StartsWith("l_premium", StringComparison.Ordinal) == true)
            return (GetDuration(productSlug, "l_premium", TimeSpan.FromSeconds(2430000)), false);
        if (productSlug?.StartsWith("test-premium", StringComparison.Ordinal) == true)
            return (TimeSpan.FromDays(3), false);
        if (productSlug?.StartsWith(premiumPlusSlug, StringComparison.Ordinal) == true)
            return (GetDuration(productSlug, premiumPlusSlug, TimeSpan.FromDays(7)), true);
        if (productSlug?.StartsWith(premiumSlug, StringComparison.Ordinal) == true)
            return (GetDuration(productSlug, premiumSlug, TimeSpan.FromDays(30)), false);
        return default;
    }

    private static TimeSpan GetDuration(string productSlug, string baseSlug, TimeSpan defaultDuration)
    {
        var suffix = productSlug.Substring(baseSlug.Length);
        if (suffix.StartsWith("-hour", StringComparison.Ordinal))
            return TimeSpan.FromHours(1);
        if (suffix.StartsWith("-day", StringComparison.Ordinal))
            return TimeSpan.FromDays(1);
        if (suffix.StartsWith("-derpy", StringComparison.Ordinal))
            return TimeSpan.FromDays(5);
        if (suffix.StartsWith("-100", StringComparison.Ordinal))
            return TimeSpan.FromDays(100);
        if (suffix.StartsWith("-weeks", StringComparison.Ordinal))
            return TimeSpan.FromDays(28);
        if (suffix.StartsWith("-week", StringComparison.Ordinal))
            return TimeSpan.FromDays(7);
        if (suffix.StartsWith("-month", StringComparison.Ordinal))
            return TimeSpan.FromDays(77);
        if (suffix.StartsWith("-quart", StringComparison.Ordinal))
            return TimeSpan.FromDays(90);
        if (suffix.StartsWith("-year", StringComparison.Ordinal))
            return TimeSpan.FromDays(365);
        return defaultDuration;
    }

    internal static void AddPremiumTimeEmblems(HashSet<string> set, TimeSpan premium, TimeSpan premiumPlus)
    {
        foreach (var (minTime, emblemId) in premiumTimeEmblems)
            if (premium >= minTime)
                set.Add(emblemId);
        foreach (var (minTime, emblemId) in premiumPlusTimeEmblems)
            if (premiumPlus >= minTime)
                set.Add(emblemId);
    }

    internal static void AddPreApiPurchaseEmblems(HashSet<string> set, int purchaseCount)
    {
        AddMilestoneEmblems(set, preApiPurchaseEmblems, purchaseCount);
    }

    private static void AddMilestoneEmblems(HashSet<string> set, (int min, string emblemId)[] milestones, int count)
    {
        foreach (var (min, emblemId) in milestones)
            if (count >= min)
                set.Add(emblemId);
    }

    private sealed record SlotProducts(Dictionary<string, PurchaseableProduct> BySlug, DateTime At);
}
