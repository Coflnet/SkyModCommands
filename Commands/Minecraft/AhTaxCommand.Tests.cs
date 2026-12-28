using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class AhTaxCommandTests
{
    [TestCase("20m", 20_000_000, 400_000)]
    [TestCase("3b", 3_000_000_000, 75_000_000)]
    public async Task ShowsListingAndSalesTaxAndRemainder(string input, long amount, long listingTax)
    {
        var socket = new TestSocket();
        // the total depends on the current mayor
        var total = amount * (double)FlipInstance.GetFeeRateForStartingBid(amount) / 100;

        await new AhTaxCommand().Execute(socket, $"\"{input}\"");

        var text = string.Concat(socket.Parts.Select(p => p.text));
        Assert.That(text, Does.Contain($"Listing tax: {McColorCodes.AQUA}{socket.FormatPrice(listingTax)} "));
        Assert.That(text, Does.Contain($"Sales tax: {McColorCodes.AQUA}{socket.FormatPrice(total - listingTax)} "));
        Assert.That(text, Does.Contain($"After taxes: {McColorCodes.AQUA}{socket.FormatPrice(amount - total)}"));
    }

    private sealed class TestSocket : MinecraftSocket
    {
        public List<ChatPart> Parts { get; } = [];
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation) => Parts.AddRange(creation(new SocketDialogBuilder(this)).Build());
    }
}
