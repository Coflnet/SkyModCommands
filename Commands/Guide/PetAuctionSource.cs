using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.EntityFrameworkCore;

namespace Coflnet.Sky.Commands.MC;

/// <summary>An active BIN auction the player could buy.</summary>
public record AuctionCandidate(string Uuid, string SellerUuid, long Price);

/// <summary>Finds the cheapest active BIN auctions of an item tag and tier (no Tier Boost held), skipping auctions known to be gone.</summary>
public interface IPetAuctionSource
{
    Task<List<AuctionCandidate>> Cheapest(string itemTag, Tier tier, string excludedSellerUuid, int count, IReadOnlyCollection<string> excludedAuctions);

    /// <summary>The auction with this uuid when it is still an active BIN of the same item tag and tier without a Tier Boost, otherwise null.</summary>
    Task<AuctionCandidate> FindActive(string auctionUuid, string itemTag, Tier tier, string excludedSellerUuid);
}

/// <summary>Reads the auction database the same way <c>/cofl lbin</c> does.</summary>
public class PetAuctionSource : IPetAuctionSource
{
    public const string TierBoostTag = "PET_ITEM_TIER_BOOST";
    private const string HeldItemKey = "heldItem";
    private readonly ItemDetails itemDetails;
    private readonly INBT nbt;

    public PetAuctionSource(ItemDetails itemDetails, INBT nbt)
    {
        this.itemDetails = itemDetails;
        this.nbt = nbt;
    }

    /// <summary>
    /// Kat rejects a pet holding a Tier Boost. The held item is indexed as an NBTLookup row (key heldItem, value the
    /// item id of the held item's tag), so the exclusion is one NOT EXISTS on the auction id.
    /// </summary>
    private IQueryable<SaveAuction> WithoutTierBoost(IQueryable<SaveAuction> auctions)
    {
        var boostId = itemDetails.GetItemIdForTag(TierBoostTag, false);
        if (boostId == 0)
            return auctions;
        return ExcludeHeldItem(auctions, nbt.GetKeyId(HeldItemKey), boostId);
    }

    internal static IQueryable<SaveAuction> ExcludeHeldItem(IQueryable<SaveAuction> auctions, short heldKey, long itemId)
        => auctions.Where(a => !a.NBTLookup.Any(l => l.KeyId == heldKey && l.Value == itemId));

    public async Task<List<AuctionCandidate>> Cheapest(string itemTag, Tier tier, string excludedSellerUuid, int count, IReadOnlyCollection<string> excludedAuctions)
    {
        var itemId = itemDetails.GetItemIdForTag(itemTag, false);
        if (itemId == 0)
            return new List<AuctionCandidate>();
        var excluded = excludedSellerUuid ?? "";
        using var context = new HypixelContext();
        var now = DateTime.UtcNow;
        var auctions = await WithoutTierBoost(context.Auctions)
            .Where(a => a.ItemId == itemId && a.Tier == tier && a.End > now && a.HighestBidAmount == 0 && a.Bin && a.AuctioneerId != excluded)
            .OrderBy(a => a.StartingBid).Take(count + excludedAuctions.Count)
            .Select(a => new { a.Uuid, a.AuctioneerId, a.StartingBid })
            .ToListAsync();
        return auctions.Where(a => !excludedAuctions.Contains(a.Uuid)).Take(count)
            .Select(a => new AuctionCandidate(a.Uuid, a.AuctioneerId, a.StartingBid)).ToList();
    }

    public async Task<AuctionCandidate> FindActive(string auctionUuid, string itemTag, Tier tier, string excludedSellerUuid)
    {
        var itemId = itemDetails.GetItemIdForTag(itemTag, false);
        if (itemId == 0)
            return null;
        var excluded = excludedSellerUuid ?? "";
        using var context = new HypixelContext();
        var now = DateTime.UtcNow;
        var found = await WithoutTierBoost(context.Auctions)
            .Where(a => a.Uuid == auctionUuid && a.ItemId == itemId && a.Tier == tier && a.End > now
                && a.HighestBidAmount == 0 && a.Bin && a.AuctioneerId != excluded)
            .Select(a => new { a.Uuid, a.AuctioneerId, a.StartingBid })
            .FirstOrDefaultAsync();
        return found == null ? null : new AuctionCandidate(found.Uuid, found.AuctioneerId, found.StartingBid);
    }
}
