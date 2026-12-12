using System;
using System.Threading.Tasks;
using Coflnet.Sky.Proxy.Client.Api;
using Coflnet.Sky.Proxy.Client.Client;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class FullAfVersionAdapterTests
{
    [TestCase("You must set it to at least 1,500,000!", 1_500_000)]
    [TestCase("You must set it to at least 500", 500)]
    public void TryExtractMinimumListingPriceParsesExpectedValue(string message, int expected)
    {
        Assert.That(FullAfVersionAdapter.TryExtractMinimumListingPrice(message, out var parsed), Is.True);
        Assert.That(parsed, Is.EqualTo(expected));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("You must set it to at least !")]
    [TestCase(null)]
    public void TryExtractMinimumListingPriceRejectsInvalidMessages(string message)
    {
        Assert.That(FullAfVersionAdapter.TryExtractMinimumListingPrice(message, out _), Is.False);
    }

    [Test]
    public async Task SwitchWhileFetchingSellPriceDoesNotSendOldInventory()
    {
        var socket = new Mock<MinecraftSocket>();
        var bazaar = new Mock<Bazaar.Client.Api.IBazaarApi>();
        socket.Setup(s => s.GetService<Bazaar.Client.Api.IBazaarApi>()).Returns(bazaar.Object);
        var history = new TaskCompletionSource<System.Collections.Generic.List<Bazaar.Client.Model.GraphResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        bazaar.Setup(b => b.GetHistoryGraphAsync("COAL", null, null, It.IsAny<bool?>(), 0, default)).Returns(history.Task);
        socket.Object.SessionInfo.ProfileId = "Apple";
        var sell = new FullAfVersionAdapter(socket.Object).RecommendBazaarSellOrder("COAL", "Coal", 64, 10);
        Assert.That(sell.IsCompleted, Is.False);
        socket.Object.SessionInfo.ProfileId = "Banana";
        history.SetResult([new()]);
        Assert.That(await sell, Is.False);
        socket.Verify(s => s.Send(It.IsAny<Response>()), Times.Never);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProfileRateLimitCoalescesRequestsAndBacksOffAcrossProfileSwitches(bool throttleInBody)
    {
        var account = Guid.NewGuid();
        var path = $"/v2/skyblock/profiles?uuid={account:N}";
        var proxy = new Mock<IProxyApi>();
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.Setup(p => p.ProxyHypixelGetAsync(path, 0, default)).Returns(response.Task);
        var first = CreateAdapter(proxy.Object, account.ToString("N"));
        var second = CreateAdapter(proxy.Object, account.ToString("D"));

        var firstLookup = first.Adapter.GetListSpace();
        var secondLookup = second.Adapter.GetListSpace();
        proxy.Verify(p => p.ProxyHypixelGetAsync(path, 0, default), Times.Once);
        if (throttleInBody)
            response.SetResult("""{"success":false,"throttle":true}""");
        else
            response.SetException(new ApiException(429, "Request limit reached"));

        Assert.That(await Task.WhenAll(firstLookup, secondLookup), Is.EqualTo(new[] { 2, 2 }));
        second.Session.ProfileId = "Banana";
        Assert.That(await second.Adapter.GetListSpace(), Is.EqualTo(2));
        proxy.Verify(p => p.ProxyHypixelGetAsync(path, 0, default), Times.Once);

        var otherAccount = Guid.NewGuid().ToString("N");
        proxy.Setup(p => p.ProxyHypixelGetAsync($"/v2/skyblock/profiles?uuid={otherAccount}", 0, default))
            .ReturnsAsync("""{"profiles":[{"selected":true,"members":{"a":{"profile":{}}}}]}""");
        Assert.That(await CreateAdapter(proxy.Object, otherAccount).Adapter.GetListSpace(), Is.EqualTo(2));
        proxy.Verify(p => p.ProxyHypixelGetAsync($"/v2/skyblock/profiles?uuid={otherAccount}", 0, default), Times.Never);
    }

    [Test]
    public async Task RateLimitedRefreshRetainsOnlyTheCurrentProfilesCapacity()
    {
        var account = Guid.NewGuid().ToString("N");
        var proxy = new Mock<IProxyApi>();
        proxy.SetupSequence(p => p.ProxyHypixelGetAsync($"/v2/skyblock/profiles?uuid={account}", 0, default))
            .ReturnsAsync("""{"profiles":[{"cute_name":"Apple","members":{"a":{},"b":{}}}]}""")
            .ThrowsAsync(new ApiException(429, "Request limit reached"));
        var (adapter, session) = CreateAdapter(proxy.Object, account);
        session.ProfileId = "Apple";
        Assert.That(await adapter.GetListSpace(), Is.EqualTo(17));
        FullAfVersionAdapter.auctionProfiles.Remove(account);
        Assert.That(await adapter.GetListSpace(), Is.EqualTo(17));
        session.ProfileId = "Banana";
        Assert.That(await adapter.GetListSpace(), Is.EqualTo(2));
        proxy.Verify(p => p.ProxyHypixelGetAsync(It.IsAny<string>(), 0, default), Times.Exactly(2));
    }

    [Test]
    public async Task CachedProfileSnapshotResolvesCurrentProfileAndIgnoresDeletedMembers()
    {
        var account = Guid.NewGuid().ToString("N");
        var path = $"/v2/skyblock/profiles?uuid={account}";
        var proxy = new Mock<IProxyApi>();
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.Setup(p => p.ProxyHypixelGetAsync(path, 0, default)).Returns(response.Task);
        var (adapter, session) = CreateAdapter(proxy.Object, account);
        var lookup = adapter.GetListSpace();

        session.ProfileId = "§aBanana ♲";
        response.SetResult("""
            {"profiles":[
              {"profile_id":"559fc483-7f6d-4c80-a69f-b07d0beb60df","cute_name":"Apple","selected":true,
               "members":{"a":{"profile":{}},"b":{"profile":{}},"c":{"profile":{"deletion_notice":{"timestamp":1}}}}},
              {"cute_name":"Banana","members":{"a":{"profile":{}}}}
            ]}
            """);

        Assert.That(await lookup, Is.EqualTo(14));
        session.ProfileId = "559fc4837f6d4c80a69fb07d0beb60df";
        Assert.That(await adapter.GetListSpace(), Is.EqualTo(17));
        session.ProfileId = "Unlisted";
        Assert.That(await adapter.GetListSpace(), Is.EqualTo(2));
        proxy.Verify(p => p.ProxyHypixelGetAsync(path, 0, default), Times.Once);
    }

    [TestCase("1", 60)]
    [TestCase("120", 120)]
    [TestCase("Wed, 21 Oct 2015 07:30:00 GMT", 120)]
    [TestCase("invalid", 60)]
    public void ProfileRateLimitHonorsLongerRetryAfter(string header, int expectedSeconds)
    {
        var headers = new Multimap<string, string>(StringComparer.OrdinalIgnoreCase);
        headers.Add("Retry-After", header);
        var error = new ApiException(429, "Request limit reached", null, headers);
        var now = new DateTimeOffset(2015, 10, 21, 7, 28, 0, TimeSpan.Zero);
        Assert.That(FullAfVersionAdapter.GetProfileRateLimitDelay(error, now), Is.EqualTo(TimeSpan.FromSeconds(expectedSeconds)));
    }

    private static (FullAfVersionAdapter Adapter, SessionInfo Session) CreateAdapter(IProxyApi proxy, string account)
    {
        var socket = new Mock<MinecraftSocket>();
        socket.Setup(s => s.GetService<IProxyApi>()).Returns(proxy);
        socket.Object.SessionInfo.McUuid = account;
        return (new FullAfVersionAdapter(socket.Object), socket.Object.SessionInfo);
    }
}
