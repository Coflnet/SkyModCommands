using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Tests;
using Coflnet.Sky.Sniper.Client.Api;
using Moq;
using NUnit.Framework;
using IMinionApiAsync = Coflnet.Sky.Api.Client.Api.IMinionApiAsync;
using MinionSetupRanking = Coflnet.Sky.Api.Client.Model.MinionSetupRanking;

namespace Coflnet.Sky.Commands.MC;

public class MinionCommandTests
{
    private sealed class RankingSocket : ModSessionLifesycleTests.TestSocket
    {
        public readonly Mock<IMinionApiAsync> Api = new();
        private readonly Mock<IBazaarApi> bazaar = new();
        private readonly Mock<ISniperApi> sniper = new();
        private readonly MinionService minions = DustMinion();

        public RankingSocket()
        {
            minions.MinionData["Ice Minion"] = minions.MinionData["Dust Minion"] with { Name = "Ice Minion" };
            bazaar.Setup(b => b.GetAllPricesAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync([]);
            sniper.Setup(s => s.ApiSniperPricesCleanGetAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, long>());
        }

        public override T GetService<T>() => Api.Object as T ?? bazaar.Object as T ?? sniper.Object as T ?? minions as T;
    }

    [Test]
    public async Task PublicRankingShowsBestSetupAndMatchesHoverDetailsByMinion()
    {
        var socket = new RankingSocket();
        socket.Api.Setup(a => a.GetMinionSetupsAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new MinionSetupRanking(
            [new("Ice Minion", 1, 900, 600, true, "Hyper Catalyst", 45, ["Compactor", "Diamond Spreading"], "Golden Hopper"),
             new("Dust Minion", 1, 700, 400, false, "Plasma Bucket", 0, [])], 12));

        var command = new MinionCommand();
        await command.Execute(socket, "\"\"");

        var parts = socket.Messages.Single();
        var text = string.Concat(parts.Select(p => p.text));
        Assert.That(text, Does.Contain("Ice Minion T1").And.Contain("900/day").And.Contain("45/day fuel")
            .And.Contain("Hyper Catalyst + Compactor + Diamond Spreading + Golden Hopper")
            .And.Contain("at least 600").And.Contain("payback at least 16h").And.Contain("12h").And.Contain("instant sell").And.Contain("before tax"));
        Assert.That(parts.Single(p => p.text.Contains("Dust Minion")).hover, Does.Contain("Plasma Bucket").And.Not.Contain("Hyper Catalyst"));
        Assert.That(parts.Any(p => p.onClick == "/cofl minion upgrades"), Is.True);
        await command.Execute(socket, "\"cheapest dust\"");
        Assert.That(string.Concat(socket.Messages.Last().Select(p => p.text)), Does.Contain("Dust Minion T1").And.Not.Contain("Ice Minion"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UnavailableSetupsKeepBaseProfitsAndWikiLinks(bool invalidResponse)
    {
        var socket = new RankingSocket();
        socket.Api.Setup(a => a.GetMinionSetupsAsync(0, It.IsAny<CancellationToken>())).ThrowsAsync(invalidResponse
            ? new System.InvalidOperationException("Bad setup response")
            : new Api.Client.Client.ApiException(503, "Prices unavailable"));

        await new MinionCommand().Execute(socket, "\"\"");

        var parts = socket.Messages.Single();
        Assert.That(parts.Any(p => p.text.Contains("Dust Minion") && p.onClick.StartsWith("https://")), Is.True);
        Assert.That(parts.Any(p => p.text.Contains("unavailable") && p.onClick == "/cofl minion"), Is.True);
    }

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
