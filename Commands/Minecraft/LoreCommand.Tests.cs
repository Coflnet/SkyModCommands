using System.Linq;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Commands.MC;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class LoreCommandTests
{
    private static DescriptionSetting WithFields(int count) =>
        new() { Fields = [Enumerable.Repeat(DescriptionField.TAG, count).ToList()] };

    [TestCase(63, 64, true)]
    [TestCase(64, 65, false)]
    [TestCase(70, 69, true)]
    [TestCase(70, 71, false)]
    public void LayoutCanNotGrowPastTheLimit(int before, int after, bool saved)
    {
        var result = LoreCommand.KeepWithinLimit(null, WithFields(before), _ => WithFields(after));

        Assert.That(result != null, Is.EqualTo(saved));
    }
}
