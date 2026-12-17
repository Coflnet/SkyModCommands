using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class BuyConfigSellerTests
{
    [Test]
    public void SellerDetails_NamesCurrentCompanyAddress()
    {
        Assert.That(BuyConfigCommand.SellerDetails, Is.EqualTo("Coflnet GmbH, Hüttenweg 14, 94556 Neuschönau, Germany"));
    }
}
