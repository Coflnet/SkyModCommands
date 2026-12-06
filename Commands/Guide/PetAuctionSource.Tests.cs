using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Core;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class PetAuctionSourceTests
{
    private const short HeldKey = 7;
    private const int BoostId = 99;

    private static SaveAuction Auction(string uuid, short key, long value)
        => new() { Uuid = uuid, NBTLookup = new List<NBTLookup> { new(key, value) } };

    [Test]
    public void PetsHoldingATierBoostAreExcluded()
    {
        var auctions = new[] { Auction("boosted", HeldKey, BoostId), Auction("other-item", HeldKey, 5), Auction("other-key", 3, BoostId) };

        var result = PetAuctionSource.ExcludeHeldItem(auctions.AsQueryable(), HeldKey, BoostId).Select(a => a.Uuid).ToList();

        result.Should().Equal("other-item", "other-key");
    }

    [Test]
    public void AuctionsWithoutAnyLookupRowsStay()
    {
        var auctions = new[] { new SaveAuction { Uuid = "plain", NBTLookup = new List<NBTLookup>() } };

        PetAuctionSource.ExcludeHeldItem(auctions.AsQueryable(), HeldKey, BoostId).Should().HaveCount(1);
    }
}
