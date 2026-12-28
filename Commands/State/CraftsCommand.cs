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

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Displays profitable crafts.",
    "Use /cofl craft ah to find crafts you can sell on the Auction House.")]
public class CraftsCommand : ReadOnlyListCommand<ProfitableCraft>
{
    private const string AuctionHouse = "ah";
    private const string Bazaar = "bazaar";
    private const string AuctionTitle = "Auction House crafts by estimated profit × market volume";
    private const string BazaarTitle = "Bazaar crafts by estimated profit";
    internal const double AssumedBazaarSellTax = 0.0125;

    protected override string Title => "Profitable crafts";

    public override bool IsPublic => true;

    protected override string NoMatchText => "No matching profitable crafts right now.";
    protected override int HidetopWithoutPremium => 3;

    private sealed record MarketTags(HashSet<string> Tags, DateTime Expires);
    private volatile MarketTags markets;
    private HashSet<string> BazaarTags => markets is { } current && current.Expires > DateTime.UtcNow ? current.Tags : null;

    public CraftsCommand()
    {
        sorters.Add("profit", a => a.OrderByDescending(EstimatedMargin));
        sorters.Add("order", (a) => a
            .Select(e =>
            {
                e.CraftCost = e.BuyOrderCraftCost;
                return e;
            }).OrderByDescending(VolumeScore));
        sorters.Add("cost", (a) => a.OrderByDescending(f => f.CraftCost));
        sorters.Add("volume", (a) => a.OrderByDescending(f => f.Volume));
        sorters.Add("percent", (a) => a.OrderByDescending(f => (f.SellPrice - f.CraftCost) / f.CraftCost));
        sorters.Add("median", (a) => a.OrderByDescending(f => f.Median - f.CraftCost));
        sorters.Add(Bazaar, a => a.Where(f => BazaarTags?.Contains(f.ItemId) == true).OrderByDescending(EstimatedMargin));
        sorters.Add(AuctionHouse, a => a.Where(f => BazaarTags?.Contains(f.ItemId) == false).OrderByDescending(VolumeScore));
    }

    protected override string GetTitle(string arguments) => FirstArgument(arguments) switch
    {
        AuctionHouse => AuctionTitle,
        Bazaar => BazaarTitle,
        _ => Title
    };

    protected override string GetPageCommand(string title, int page) => title switch
    {
        AuctionTitle => $"/cofl craft {AuctionHouse} {page}",
        BazaarTitle => $"/cofl craft {Bazaar} {page}",
        _ => base.GetPageCommand(title, page)
    };

    private static string FirstArgument(string arguments) => arguments.Split(' ')[0];

    private double VolumeScore(ProfitableCraft craft) => EstimatedMargin(craft) * craft.Volume;

    private double EstimatedMargin(ProfitableCraft craft)
        => EstimatedMargin(craft, BazaarTags?.Contains(craft.ItemId));

    private static double EstimatedMargin(ProfitableCraft craft, bool? bazaar)
        => bazaar switch
        {
            true => craft.SellPrice * (1 - AssumedBazaarSellTax) - craft.CraftCost,
            false => FlipInstance.ProfitAfterFees((long)craft.SellPrice, (long)craft.CraftCost),
            null => craft.SellPrice - craft.CraftCost
        };

    protected override void Format(MinecraftSocket socket, DialogBuilder db, ProfitableCraft elem)
    {
        var ingredients = string.Join('\n', elem.Ingredients.Select(i => FormatIngredientText(socket, i)));
        var bazaar = BazaarTags?.Contains(elem.ItemId);
        var (market, fees) = bazaar switch
        {
            true => ("Bazaar", "with 1.25% estimated sell tax"),
            false => ("Auction House", "after estimated auction fees"),
            null => ("Market unverified", "before fees")
        };
        var estimate = socket.FormatPrice(EstimatedMargin(elem, bazaar));
        var hoverText = $"{McColorCodes.GRAY}Ingredients for {elem.ItemName}:\n" + ingredients
            + $"\n{McColorCodes.GRAY}Estimated sale per item: {McColorCodes.GOLD}{socket.FormatPrice(elem.SellPrice)}"
            + $"\n{McColorCodes.GRAY}Estimated craft cost per item: {McColorCodes.GOLD}{socket.FormatPrice(elem.CraftCost)}"
            + $"\n{McColorCodes.GRAY}Estimated profit per item: {McColorCodes.AQUA}{estimate} {McColorCodes.GRAY}({fees})"
            + $"\n{McColorCodes.GRAY}Market volume: {McColorCodes.GREEN}{socket.FormatPrice(elem.Volume)}";
        var unlock = elem.ReqSkill is { } skill ? $"the recipe and {skill.Name} {skill.Level}" : "the recipe unlock";
        hoverText += $"\n{McColorCodes.YELLOW}Check {unlock} on your current profile before buying.";
        var click = $"/cofl recipe {elem.ItemId}";
        if (elem.ItemId == "???")
        {
            click = "/cofl buy starter_premium";
            hoverText = $"{McColorCodes.GRAY}You need starter premium or higher to see the top 3\n{McColorCodes.YELLOW}Click to buy a tier";
        }
        var subcrafts = elem.Ingredients.Where(i => i.Type == "craft").ToList();
        var savings = subcrafts.Sum(i => Math.Max(0, i.BuyOrderCost - i.Cost));
        var highlight = subcrafts.Count == 0 ? "" : $" {McColorCodes.GREEN}[Subcraft{(savings > 0 ? $" saves {socket.FormatPrice(savings)}" : " ingredients")}]";
        var profitLabel = bazaar == null ? "Est. profit before fees" : "Est. profit after fees";
        db.MsgLine($" {elem.ItemName} {McColorCodes.GRAY}[{market}] {profitLabel}: {McColorCodes.AQUA}{estimate} per item{highlight} {McColorCodes.YELLOW}[Open Recipe]", click, hoverText);
    }

    private static string FormatIngredientText(MinecraftSocket socket, Ingredient i)
    {
        if (i.Type == "craft")
            return $"{McColorCodes.GREEN} Subcraft {McColorCodes.GOLD}{i.ItemId} {McColorCodes.AQUA}x{i.Count} {McColorCodes.GRAY}cost ~{McColorCodes.GOLD}{socket.FormatPrice(i.Cost)}"
                + (i.BuyOrderCost > i.Cost ? $"{McColorCodes.GREEN} (saves {socket.FormatPrice(i.BuyOrderCost - i.Cost)})" : "")
                + $"\n{McColorCodes.GRAY}   Open Recipe to see what to use";
        return $"{i.ItemId} {McColorCodes.AQUA}x{i.Count} {McColorCodes.GRAY}cost {McColorCodes.GOLD}{socket.FormatPrice(i.Cost)}";
    }

    protected override async Task<IEnumerable<ProfitableCraft>> GetElements(MinecraftSocket socket, string val)
    {
        var craftApi = socket.GetService<ICraftsApi>();
        var filter = FirstArgument(val);
        if (filter == AuctionHouse && socket.SessionInfo.IsNotFlipable)
            throw new CoflnetException("craft_auction_unavailable", "Auction trading is unavailable here. Switch to a trading profile in the Hub, or browse recipes with /cofl craft.");
        var marketsTask = LoadBazaarTags(socket);
        var craftsTask = LoadCrafts(craftApi);
        var crafts = await EligibleCrafts(socket, craftsTask, filter == AuctionHouse);
        await marketsTask;
        if (BazaarTags == null && filter is AuctionHouse or Bazaar)
            throw new CoflnetException("craft_market_unavailable", $"Couldn't verify which crafts sell on this market. Run /cofl craft {filter} again in a moment.");
        return crafts.OrderByDescending(VolumeScore);
    }

    private static async Task<List<ProfitableCraft>> EligibleCrafts(MinecraftSocket socket, Task<List<ProfitableCraft>> craftsTask, bool requireEligibility)
    {
        // filtering by unlocked recipes reads the players skills from player state
        if (await socket.GetService<PlayerDataAccess>().CanReadOwn(socket))
        {
            try
            {
                return await socket.GetService<IProfileClient>().FilterProfitableCrafts(craftsTask, socket.SessionInfo.McUuid, "current");
            }
            catch (Exception e)
            {
                socket.Error(e, "filtering crafts for profile");
            }
        }
        var crafts = await craftsTask;
        if (requireEligibility)
            throw new CoflnetException("craft_eligibility_unavailable", "Couldn't check which recipes you can craft. Try /cofl craft ah again in a moment, or browse all crafts with /cofl craft.");
        socket.Dialog(db => db.MsgLine("Recipe unlocks couldn't be checked for your profile. Showing crafts with eligibility unverified."));
        return crafts;
    }

    private async Task LoadBazaarTags(MinecraftSocket socket)
    {
        if (BazaarTags != null)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var tags = await socket.GetService<IItemsApi>().ItemsBazaarTagsGetAsync(cancellationToken: timeout.Token);
            if (tags is { Count: > 0 })
                markets = new MarketTags(new HashSet<string>(tags, StringComparer.Ordinal), DateTime.UtcNow.AddHours(1));
        }
        catch (Exception e)
        {
            socket.Error(e, "loading Bazaar tags for crafts");
        }
    }

    protected override IEnumerable<ProfitableCraft> FilterElementsForProfile(MinecraftSocket socket, IEnumerable<ProfitableCraft> elements)
    {
        var profitable = elements.Where(f => EstimatedMargin(f) > 0).ToList();
        if (socket.SessionInfo.KnownPurse is not long purse || purse < 0)
            return profitable;
        var filtered = profitable.Where(f => f.CraftCost <= purse).ToList();
        var removed = profitable.Count - filtered.Count;
        if (removed > 0)
            socket.Dialog(db => db.MsgLine($"Filtered {removed} crafts that cost more than your purse ({socket.FormatPrice(purse)})"));
        return filtered;
    }

    private static async Task<List<ProfitableCraft>> LoadCrafts(ICraftsApi craftApi)
    {
        var data = await craftApi.GetProfitableAsync();
        return data?.ToList() ?? new List<ProfitableCraft>();
    }

    protected override string GetId(ProfitableCraft elem)
    {
        return elem.ItemId + elem.Median;
    }
}
