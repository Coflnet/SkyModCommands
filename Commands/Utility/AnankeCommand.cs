using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.ModCommands.Dialogs;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription(
    "Lists the top potential flips for",
    "Experimentation Table RNG meter progress granted by Ananke Feathers")]
public class AnankeCommand : ReadOnlyListCommand<AnankeCommand.Element>
{
    public override bool IsPublic => true;

    // Progress granted per feather, they only work on the experimentation table
    private static Dictionary<string, double> progressPerFeather = new()
    {
        { "Experimentation Table", 100_000 }
    };

    // Map items to their RNG meter types and experience requirements
    private static Dictionary<string, (string meterType, double expTarget, long unlockCost)> itemData = new()
    {
        { "TITANIC_EXPERIENCE_BOTTLE", ("Experimentation Table", 150_000, 0) },
        { "EXPERIMENT_THE_FISH", ("Experimentation Table", 500_000, 0) },
        { "METAPHYSICAL_SERUM", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_SCAVENGER_5", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_SHARPNESS_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_LIFE_STEAL_4", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_POWER_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_ENDER_SLAYER_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_THUNDERBOLT_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_GROWTH_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_CHANCE_4", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_BLAST_PROTECTION_6", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_RESPITE_3", ("Experimentation Table", 150_000, 0) },
        { "ENCHANTMENT_PROJECTILE_PROTECTION_6", ("Experimentation Table", 150_000, 0) },
        { "PESTHUNTING_GUIDE", ("Experimentation Table", 500_000, 0) },
        { "SEVERED_PINCER", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_CHANCE_5", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_THUNDERLORD_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_GIANT_KILLER_7",("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_GRAVITY_6", ("Experimentation Table", 500_000, 0) },
        { "GOLDEN_BOUNTY", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_CRITICAL_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_SNIPE_4", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_LIFE_STEAL_5", ("Experimentation Table", 500_000, 0) },
        { "GOLD_BOTTLE_CAP", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_LOOTING_5", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_FIRST_STRIKE_5", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_FIRE_PROTECTION_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_CUBISM_6", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_TRIPLE_STRIKE_5", ("Experimentation Table", 500_000, 0) },
        { "CHAIN_END_TIMES", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_DRAIN_5", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_CLEAVE_6", ("Experimentation Table", 500_000, 0) },
        { "OCTOPUS_TENDRIL", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_TITAN_KILLER_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_LUCK_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_EXECUTE_6", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_POWER_7", ("Experimentation Table", 500_000, 0) },
        { "TROUBLED_BUBBLE", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_PROJECTILE_PROTECTION_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_GROWTH_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_SHARPNESS_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_VENOMOUS_6", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_PROTECTION_7", ("Experimentation Table", 500_000, 0) },
        { "ENCHANTMENT_PROSECUTE_6", ("Experimentation Table", 500_000, 0) },
    };

    // Dynamically populated costs dictionary
    private static Dictionary<string, (double feathers, long unlockCost)> costs = PopulateCosts();

    private static Dictionary<string, (double feathers, long unlockCost)> PopulateCosts()
    {
        var result = new Dictionary<string, (double feathers, long unlockCost)>();

        foreach (var (itemTag, (meterType, expTarget, unlockCost)) in itemData)
        {
            if (progressPerFeather.TryGetValue(meterType, out var progressValue))
            {
                var feathersRequired = expTarget / progressValue;
                result[itemTag] = (feathersRequired, unlockCost);
            }
            else
            {
                Console.WriteLine($"Warning: Unknown meter type '{meterType}' for item '{itemTag}'");
            }
        }

        return result;
    }

    protected override void Format(MinecraftSocket socket, DialogBuilder db, Element item)
    {
        var profit = (item.SellPrice - item.Cost - item.UnlockCost) / item.FeathersRequired;
        db.MsgLine($" {item.Name} {McColorCodes.GRAY}for {(profit > 0 ? McColorCodes.AQUA : McColorCodes.RED)}{socket.FormatPrice(profit)} coins per feather",
                    "https://sky.coflnet.com/item/" + item.Tag,
                    $"Requires {McColorCodes.AQUA}{socket.FormatPrice(item.FeathersRequired)} feathers{McColorCodes.GRAY}, total cost: {McColorCodes.AQUA}{socket.FormatPrice(item.Cost + item.UnlockCost)} coins\n"
                    + (item.UnlockCost > 0 ? $"Unlock cost: {McColorCodes.AQUA}{socket.FormatPrice(item.UnlockCost)} coins{McColorCodes.GRAY}(included in total)\n" : "")
                    + $"Profit buying feathers at ah: {McColorCodes.AQUA}{socket.FormatPrice(item.SellPrice - item.Cost - item.UnlockCost)} coins\n"
                    + $"{McColorCodes.GRAY}Estimated sell value: {McColorCodes.AQUA}{socket.FormatPrice(item.SellPrice)} coins\n"
                    + "Click to check history on website");
    }

    protected override async Task<IEnumerable<Element>> GetElements(MinecraftSocket socket, string val)
    {
        var namesTask = socket.GetService<Items.Client.Api.IItemsApi>().ItemNamesGetAsync();
        var bazaarTask = socket.GetService<IBazaarApi>().GetAllPricesAsync();
        var cleanPrices = await socket.GetService<ISniperClient>().GetCleanPrices();
        var names = (await namesTask)?.ToDictionary(i => i.Tag, i => i.Name) ?? [];
        foreach (var listing in await bazaarTask)
        {
            cleanPrices[listing.ProductId] = (long)listing.BuyPrice;
        }
        var itemService = socket.GetService<HypixelItemService>();
        var all = new List<Element>();
        var featherPrice = cleanPrices.GetValueOrDefault("ANANKE_FEATHER");
        foreach (var item in costs)
        {
            if (!cleanPrices.TryGetValue(item.Key, out var price))
            {
                Console.WriteLine($"Price for {item.Key} not found in clean prices, skipping.");
                continue;
            }
            var (feathersRequired, unlockCost) = item.Value;
            var costOfFeathers = (long)(featherPrice * (feathersRequired + 0.01));
            all.Add(new Element
            {
                Name = names.GetValueOrDefault(item.Key, item.Key),
                Tag = item.Key,
                Cost = costOfFeathers,
                FeathersRequired = feathersRequired,
                SellPrice = price,
                UnlockCost = unlockCost
            });
        }
        return all.OrderByDescending(e => (e.SellPrice - e.Cost - e.UnlockCost));
    }

    protected override void PrintSumary(MinecraftSocket socket, DialogBuilder db, IEnumerable<Element> elements, IEnumerable<Element> toDisplay)
    {
        db.MsgLine($"Assuming you can buy all required feathers at {McColorCodes.AQUA}{socket.FormatPrice(toDisplay.Average(e => e.Cost / e.FeathersRequired))} coins");
    }

    protected override string GetId(Element elem)
    {
        return elem.Tag;
    }

    public class AnankeCost
    {
        public string Tag { get; set; }
        public double FeathersRequired { get; set; }
        public long UnlockCost { get; set; }
    }
    public class Element
    {
        public string Tag { get; set; }
        public long SellPrice { get; set; }
        public long Cost { get; set; }
        public double FeathersRequired { get; set; }
        public string AuctionUuid { get; set; }
        public long UnlockCost { get; set; }
        public string Name { get; internal set; }
    }
}
