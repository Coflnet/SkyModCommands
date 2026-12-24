using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.Sniper.Client.Api;

namespace Coflnet.Sky.Commands.MC;

public class MinionCommand : ReadOnlyListCommand<MinionService.MinionEffect>
{
    protected override string Title => "Top Minions by profit";
    public MinionCommand()
    {
        sorters.Add("cost", list => list.OrderByDescending(e => e.craftCostEst));
        sorters.Add("nbc", list => list.OrderByDescending(e => e.nbcSellPerDay));
        sorters.Add("cheapest", list => list.OrderBy(e => e.craftCostEst));
    }
    protected override void Format(MinecraftSocket socket, DialogBuilder db, MinionService.MinionEffect elem)
    {
        db.MsgLine($" {elem.name} {McColorCodes.RED}{socket.FormatPrice(elem.craftCostEst)}/minion {McColorCodes.GRAY}is {McColorCodes.AQUA}{socket.FormatPrice(elem.profitPerDay)} per day",
            "https://hypixel-skyblock.fandom.com/wiki/" + elem.name.Replace(" ", "_"),
            $"Profit per day: {McColorCodes.AQUA}{socket.FormatPrice(elem.profitPerDay)}\n" +
            $"Estimated cost to craft: {McColorCodes.RED}{socket.FormatPrice(elem.craftCostEst)}\n" +
            $"Estimated NPC sell per day: {McColorCodes.GOLD}{socket.FormatPrice(elem.nbcSellPerDay)}\n" +
            $"Delay per action: {McColorCodes.YELLOW}{elem.minionData.TierDelay.Last()} seconds\n" +
            $"Products: {McColorCodes.GREEN}{string.Join(", ", elem.minionData.Products.Where(p => p.Tag != null).Select(p => p.Tag))}\n" +
            $"{McColorCodes.YELLOW}Click to view on the Skyblock Wiki");
    }

    protected override async Task<IEnumerable<MinionService.MinionEffect>> GetElements(MinecraftSocket socket, string val)
    {
        var sniperTask = socket.GetService<ISniperApi>().ApiSniperPricesCleanGetAsync();
        var bazaar = await socket.GetService<IBazaarApi>().GetAllPricesAsync();
        var minionService = socket.GetService<MinionService>();
        return Evaluate(minionService, bazaar, await sniperTask);
    }

    /// <summary>
    /// Products are valued at what instant selling them pays, upgrade materials at what instant buying them costs.
    /// </summary>
    internal static List<MinionService.MinionEffect> Evaluate(MinionService minionService, IEnumerable<ItemPrice> bazaar, Dictionary<string, long> sniper)
    {
        var sellPrices = bazaar.ToDictionary(i => i.ProductId, i => i.SellPrice);
        var buyPrices = bazaar.Where(i => i.BuyPrice > 0).ToDictionary(i => i.ProductId, i => i.BuyPrice);
        AddMissing(sellPrices, sniper);
        AddMissing(buyPrices, sniper);
        var craftCosts = minionService.GetCurrentEffects(buyPrices).ToDictionary(e => e.name, e => e.craftCostEst);
        return minionService.GetCurrentEffects(sellPrices)
            .Select(e => e with { craftCostEst = craftCosts[e.name] })
            .OrderByDescending(e => e.profitPerDay).ToList();
    }

    // sniper also carries averaged bazaar values, those must not replace the live bazaar prices
    private static void AddMissing(Dictionary<string, double> prices, Dictionary<string, long> sniper)
    {
        foreach (var item in sniper)
        {
            prices.TryAdd(item.Key, item.Value);
        }
    }

    protected override string GetId(MinionService.MinionEffect elem)
    {
        return elem.name;
    }
}
