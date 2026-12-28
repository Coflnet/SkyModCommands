using System.Linq;
using Coflnet.Sky.ModCommands.Dialogs;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class MayorFlipsCommandTests : MayorFlipsCommand
{
    // while the polls are closed the next mayor is unknown and the service repeats the current one
    [TestCase("Diana", "after Diana leaves")]
    [TestCase("Derpy", "with Derpy")]
    public void LineTellsWhichMayorTheChangeBelongsTo(string nextMayor, string expected)
    {
        var db = DialogBuilder.New;
        Format(new MinecraftSocket(), db, new Element
        {
            ItemName = "Griffin Feather",
            ItemTag = "GRIFFIN_FEATHER",
            AverageMayorMedianDiff = 0.12,
            CurrentMayor = "Diana",
            NextMayor = nextMayor
        });

        Assert.That(string.Concat(db.Build().Select(p => p.text)), Does.Contain(expected));
    }
}
