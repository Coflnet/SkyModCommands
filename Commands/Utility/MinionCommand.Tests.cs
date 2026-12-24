using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class MinionCommandTests
{
    [Test]
    public void ProductsUseInstantSellPriceAndCraftCostInstantBuyPrice()
    {
        var bazaar = new[] { new ItemPrice { ProductId = "DUST", BuyPrice = 100, SellPrice = 8 } };
        var sniper = new Dictionary<string, long> { { "DUST", 50 }, { "PICKAXE", 30 } };

        var effect = MinionCommand.Evaluate(DustMinion(), bazaar, sniper).Single();

        // one harvest of 1 dust every 2 * 432 seconds is 100 per day
        Assert.That(effect.profitPerDay, Is.EqualTo(100 * 8).Within(0.001));
        Assert.That(effect.craftCostEst, Is.EqualTo(10 * 100 + 30).Within(0.001));
    }

    private static MinionService DustMinion()
    {
        var dust = new MinionService.Product("Dust", 1, 1, null, null) { Tag = "DUST" };
        var upgrade = new List<MinionService.Cost>
        {
            new("Dust", 10) { Tag = "DUST" },
            new("Pickaxe", 1) { Tag = "PICKAXE" }
        };
        var minion = new MinionService.Minion("Dust Minion", [432], [64], "Mining", [upgrade], [dust]);
        return new MinionService { MinionData = new() { { minion.Name, minion } } };
    }
}
