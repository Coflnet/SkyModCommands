using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription(
    "Calculates the auction house tax for a given sell amount",
    "Shows listing and sales tax separately and what is left after both",
    "Honors fee changes of Derpy",
    "Usage: /cofl ahtax <sellAmount>")]
public class AhTaxCommand : ArgumentsCommand
{
    protected override string Usage => "<sellAmount>";
    public override bool IsPublic => true;
    protected override Task Execute(IMinecraftSocket socket, Arguments args)
    {
        var sellAmount = NumberParser.Double(args["sellAmount"]);
        var feerate = FlipInstance.GetFeeRateForStartingBid((long)sellAmount);
        var listingRate = GetListingRate((long)sellAmount);
        var total = sellAmount * feerate / 100;
        var listingTax = sellAmount * listingRate / 100;
        socket.Dialog(db => db.MsgLine($"At {McColorCodes.AQUA}{socket.FormatPrice(sellAmount)} {McColorCodes.RESET}ah tax is {McColorCodes.AQUA}{socket.FormatPrice(total)} {McColorCodes.GRAY}({feerate}%).")
            .MsgLine($"Listing tax: {McColorCodes.AQUA}{socket.FormatPrice(listingTax)} {McColorCodes.GRAY}({listingRate}%)")
            .MsgLine($"Sales tax: {McColorCodes.AQUA}{socket.FormatPrice(total - listingTax)} {McColorCodes.GRAY}({feerate - listingRate}%)")
            .MsgLine($"After taxes: {McColorCodes.AQUA}{socket.FormatPrice(sellAmount - total)}"));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Percentage charged when listing; the rest of the total fee rate is charged on sale
    /// </summary>
    internal static float GetListingRate(long amount) => amount switch
    {
        >= 100_000_000 => 2.5f,
        > 10_000_000 => 2f,
        _ => 1f
    };
}