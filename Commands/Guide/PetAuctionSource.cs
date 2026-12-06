using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.EntityFrameworkCore;

namespace Coflnet.Sky.Commands.MC;

/// <summary>An active BIN auction the player could buy.</summary>
public record AuctionCandidate(string Uuid, string SellerUuid, long Price);

/// <summary>Finds the cheapest active BIN auctions of an item tag and tier, skipping auctions known to be gone.</summary>
public interface IPetAuctionSource
{
    Task<List<AuctionCandidate>> Cheapest(string itemTag, Tier tier, string excludedSellerUuid, int count, IReadOnlyCollection<string> excludedAuctions);
}

/// <summary>Reads the auction database the same way <c>/cofl lbin</c> does.</summary>
public class PetAuctionSource : IPetAuctionSource
{
    private readonly ItemDetails itemDetails;

    public PetAuctionSource(ItemDetails itemDetails)
    {
        this.itemDetails = itemDetails;
    }

    public async Task<List<AuctionCandidate>> Cheapest(string itemTag, Tier tier, string excludedSellerUuid, int count, IReadOnlyCollection<string> excludedAuctions)
    {
        var itemId = itemDetails.GetItemIdForTag(itemTag, false);
        if (itemId == 0)
            return new List<AuctionCandidate>();
        var excluded = excludedSellerUuid ?? "";
        using var context = new HypixelContext();
        var now = DateTime.UtcNow;
        var auctions = await context.Auctions
            .Where(a => a.ItemId == itemId && a.Tier == tier && a.End > now && a.HighestBidAmount == 0 && a.Bin && a.AuctioneerId != excluded)
            .OrderBy(a => a.StartingBid).Take(count + excludedAuctions.Count)
            .Select(a => new { a.Uuid, a.AuctioneerId, a.StartingBid })
            .ToListAsync();
        return auctions.Where(a => !excludedAuctions.Contains(a.Uuid)).Take(count)
            .Select(a => new AuctionCandidate(a.Uuid, a.AuctioneerId, a.StartingBid)).ToList();
    }
}
