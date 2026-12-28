using System.Linq;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.ModCommands.Dialogs;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

[SetCulture("en-US")]
public class ForgeCommandTests : ForgeCommand
{
    // a Tungsten Key showed a loss because its craft cost contains 400k for occupying the forge slot
    [TestCase(3_000_000, "§c3,000,000§7->§a3,400,000 §7(§b+332,000 ")]
    [TestCase(3_400_000, "§c3,400,000§7->§a3,400,000 §7(§c-68,000 ")]
    public void ShowsMaterialCostWithoutForgeSlotPremium(double materials, string expected)
    {
        var db = DialogBuilder.New;
        Format(new MinecraftSocket(), db, new ForgeFlip
        {
            CraftData = new()
            {
                ItemName = "Tungsten Key",
                SellPrice = 3_400_000,
                CraftCost = materials + 400_000,
                Ingredients = [new() { ItemId = "REFINED_TUNGSTEN", Count = 1, Cost = materials }]
            }
        });

        Assert.That(string.Concat(db.Build().Select(p => p.text)), Does.Contain(expected));
    }
}
