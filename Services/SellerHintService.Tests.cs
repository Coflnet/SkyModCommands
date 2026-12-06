using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Proxy.Client.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class SellerHintServiceTests
{
    private Mock<IBaseApi> api = null!;
    private DateTime now;
    private SellerHintService service = null!;

    [SetUp]
    public void Setup()
    {
        api = new Mock<IBaseApi>();
        api.Setup(a => a.BaseAhPlayerIdPostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        service = new SellerHintService(api.Object, NullLogger<SellerHintService>.Instance, () => now);
    }

    private void VerifyHints(string seller, int times)
        => api.Verify(a => a.BaseAhPlayerIdPostAsync(seller, SellerHintService.HintSource, 0, It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Test]
    public void HintsOncePerSellerAndMinute()
    {
        service.Hint("a");
        service.Hint("a");
        now += TimeSpan.FromSeconds(59);
        service.Hint("a");

        VerifyHints("a", 1);
    }

    [Test]
    public void HintsAgainAfterTheMinute_AndOtherSellersIndependently()
    {
        service.Hint("a");
        service.Hint("b");
        now += SellerHintService.MinInterval;
        service.Hint("a");

        VerifyHints("a", 2);
        VerifyHints("b", 1);
    }

    [Test]
    public void TheCallIsGivenACancellableTimeout()
    {
        CancellationToken seen = default;
        api.Setup(a => a.BaseAhPlayerIdPostAsync("a", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, CancellationToken>((_, _, _, t) => seen = t).Returns(Task.CompletedTask);

        service.Hint("a");

        Assert.That(seen.CanBeCanceled, Is.True);
    }

    [Test]
    public void HintsKeepWorkingAcrossThePruneInterval()
    {
        for (var i = 0; i < 50; i++)
            service.Hint("s" + i);
        now += TimeSpan.FromMinutes(5);
        service.Hint("s1");
        service.Hint("s1");

        VerifyHints("s1", 2);
    }

    [Test]
    public void EmptySellerIsIgnored()
    {
        service.Hint("");
        service.Hint(null!);

        api.VerifyNoOtherCalls();
    }

    [Test]
    public void AFailingCallDoesNotThrow()
    {
        api.Setup(a => a.BaseAhPlayerIdPostAsync("x", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        Assert.DoesNotThrow(() => service.Hint("x"));
    }
}
