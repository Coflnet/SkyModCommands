using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class CraftsCommandTests : CraftsCommand
{
    [TestCase("craft", true)]
    [TestCase(null, false)]
    public void HighlightsSavingsOnlyForSelectedSubcrafts(string type, bool highlighted)
    {
        var db = DialogBuilder.New;
        Format(new MinecraftSocket(), db, new ProfitableCraft
        {
            ItemId = "TEST",
            ItemName = "Test",
            Ingredients = new() { new() { ItemId = "DIAMOND", Count = 2, Cost = 400, BuyOrderCost = 800, Type = type } }
        });

        var part = db.Build().Single(p => p.onClick == "/cofl recipe TEST");
        Assert.That(part.text.Contains("Subcraft saves 400"), Is.EqualTo(highlighted));
    }

    [Test]
    public async Task AuctionFilter_UsesVerifiedMarketAndRecipeData_PreservesBudgetAndNextPage()
    {
        var rows = Enumerable.Range(1, 15).Select(i => Craft($"AUCTION_{i}")).ToList();
        rows.AddRange([Craft("BAZAAR_ONLY"), Craft("LOCKED_RECIPE"), Craft("TOO_EXPENSIVE", cost: 1001)]);
        var socket = new CraftSocket(rows, ["BAZAAR_ONLY"]);
        var command = new CraftsCommand();

        await command.Execute(socket, JsonConvert.SerializeObject("ah"));

        var recipes = socket.Parts.Where(p => p.onClick?.StartsWith("/cofl recipe ", StringComparison.Ordinal) == true).ToList();
        Assert.That(recipes, Has.Count.EqualTo(14));
        Assert.That(recipes.All(p => p.onClick.StartsWith("/cofl recipe AUCTION_") && p.text.Contains("[Auction House]")
            && p.hover.Contains("Estimated craft cost per item") && p.hover.Contains("after estimated auction fees")));
        Assert.That(socket.Parts.Any(p => p.onClick == "/cofl craft ah 2"));
        socket.Parts.Clear();

        await command.Execute(socket, JsonConvert.SerializeObject("ah 2"));

        Assert.That(socket.Parts.Count(p => p.onClick?.StartsWith("/cofl recipe AUCTION_", StringComparison.Ordinal) == true), Is.EqualTo(1));
    }

    [Test]
    public async Task AuctionFilter_RetainsTheStarterPremiumGate()
    {
        var socket = new CraftSocket(Enumerable.Range(1, 6).Select(i => Craft($"AUCTION_{i}")).ToList(), ["BAZAAR_ONLY"], hasStarter: false);

        await new CraftsCommand().Execute(socket, JsonConvert.SerializeObject("ah"));

        Assert.That(socket.Parts.Any(p => p.text.Contains("require starter premium")));
        Assert.That(socket.Parts.Any(p => p.onClick == "/cofl recipe AUCTION_1"), Is.False);
    }

    [Test]
    public void AuctionFilter_DoesNotTreatMissingMarketDataAsAuctionHouse()
    {
        var socket = new CraftSocket([Craft("BAZAAR_ONLY")], []);

        var error = Assert.ThrowsAsync<CoflnetException>(() => new CraftsCommand().Execute(socket, JsonConvert.SerializeObject("ah")));

        Assert.That(error.Slug, Is.EqualTo("craft_market_unavailable"));
        Assert.That(socket.Parts, Is.Empty);
    }

    [Test]
    public async Task UnverifiedMarketsUseGrossProfitWithoutClaimingAuctionEligibility()
    {
        var socket = new CraftSocket([Craft("UNKNOWN", sell: 2000)], []);

        await new CraftsCommand().Execute(socket, JsonConvert.SerializeObject(""));

        var row = socket.Parts.Single(p => p.onClick == "/cofl recipe UNKNOWN");
        Assert.That(row.text, Does.Contain("Market unverified").And.Contain("before fees"));
    }

    [Test]
    public async Task BazaarRow_ShowsEstimatedProfitAfterBazaarTax()
    {
        var socket = new CraftSocket([Craft("BAZAAR_ONLY", cost: 1000, sell: 2000)], ["BAZAAR_ONLY"]);

        await new CraftsCommand().Execute(socket, JsonConvert.SerializeObject(""));

        var row = socket.Parts.Single(p => p.onClick == "/cofl recipe BAZAAR_ONLY");
        Assert.That(row.text, Does.Contain("[Bazaar]").And.Contain("Est. profit after fees").And.Contain("975"));
        Assert.That(row.hover, Does.Contain("1.25% estimated sell tax"));
    }

    [Test]
    public async Task KnownEmptyPurseAndRestrictedProfilesCannotGetAuctionSuggestions()
    {
        var socket = new CraftSocket([Craft("AUCTION")], ["BAZAAR_ONLY"]);
        socket.SessionInfo.Purse = 0;
        var command = new CraftsCommand();
        await command.Execute(socket, JsonConvert.SerializeObject("ah"));
        Assert.That(socket.Parts.Any(p => p.onClick == "/cofl recipe AUCTION"), Is.False);
        Assert.That(socket.Parts.Any(p => p.text.Contains("more than your purse")));

        socket.SessionInfo.IsIronman = true;
        var error = Assert.ThrowsAsync<CoflnetException>(() => command.Execute(socket, JsonConvert.SerializeObject("ah")));
        Assert.That(error.Slug, Is.EqualTo("craft_auction_unavailable"));
    }

    [TestCase("")]
    [TestCase("bazaar")]
    public async Task OmitLossesAfterEstimatedFees(string filter)
    {
        var socket = new CraftSocket([Craft("LOSS", sell: 1011), Craft("GAIN")], ["LOSS", "GAIN"]);
        await new CraftsCommand().Execute(socket, JsonConvert.SerializeObject(filter));
        Assert.That(socket.Parts.Any(p => p.onClick == "/cofl recipe LOSS"), Is.False);
        Assert.That(socket.Parts.Any(p => p.onClick == "/cofl recipe GAIN"));
    }

    private static ProfitableCraft Craft(string tag, int cost = 1000, int sell = 3000)
        => new() { ItemId = tag, ItemName = tag, CraftCost = cost, SellPrice = sell, Median = 9999, Volume = 5, Ingredients = [] };

    private sealed class CraftSocket : MinecraftSocket
    {
        private readonly ICraftsApi crafts;
        private readonly IItemsApi items;
        private readonly IProfileClient profile;
        private readonly PlayerDataAccess access = new(Mock.Of<McConnect.Api.IConnectApi>());
        public readonly List<ChatPart> Parts = new();

        public CraftSocket(List<ProfitableCraft> rows, List<string> bazaarTags, bool hasStarter = true)
        {
            SessionInfo.McUuid = "11112222333344445555666677778888";
            SessionInfo.VerifiedMc = true;
            SessionInfo.Purse = 1000;
            sessionLifesycle = new ModSessionLifesycle(this)
            {
                TierManager = Mock.Of<IAccountTierManager>(t => t.HasAtLeast(AccountTier.STARTER_PREMIUM) == hasStarter)
            };
            var craftsApi = new Mock<ICraftsApi>();
            craftsApi.Setup(c => c.GetProfitableAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(rows);
            crafts = craftsApi.Object;
            var itemsApi = new Mock<IItemsApi>();
            itemsApi.Setup(a => a.ItemsBazaarTagsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(bazaarTags);
            items = itemsApi.Object;
            var profileApi = new Mock<IProfileClient>();
            profileApi.Setup(p => p.FilterProfitableCrafts(It.IsAny<Task<List<ProfitableCraft>>>(), SessionInfo.McUuid, "current"))
                .ReturnsAsync(rows.Where(c => c.ItemId != "LOCKED_RECIPE").ToList());
            profile = profileApi.Object;
        }

        public override T GetService<T>() => crafts as T ?? items as T ?? profile as T ?? access as T;
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
            => Parts.AddRange(creation(new SocketDialogBuilder(this)).Build());
        public override bool SendMessage(params ChatPart[] parts)
        {
            Parts.AddRange(parts);
            return true;
        }
    }
}
