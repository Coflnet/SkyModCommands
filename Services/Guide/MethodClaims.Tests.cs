using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

public class MethodClaimsTests
{
    private ConnectionMultiplexer firstRedis;
    private ConnectionMultiplexer secondRedis;
    private RedisKey key;
    private MethodClaims first;
    private MethodClaims second;

    [SetUp]
    public async Task SetUp()
    {
        var connection = Environment.GetEnvironmentVariable("SKYMOD_TEST_REDIS");
        if (string.IsNullOrWhiteSpace(connection))
            Assert.Ignore("Set SKYMOD_TEST_REDIS to a disposable local Redis server to run these tests.");

        key = $"sky-mod-commands:test:task-method-claims:{Guid.NewGuid():N}";
        firstRedis = await ConnectionMultiplexer.ConnectAsync(connection);
        secondRedis = await ConnectionMultiplexer.ConnectAsync(connection);
        first = new MethodClaims(firstRedis, key);
        second = new MethodClaims(secondRedis, key);
    }

    [TearDown]
    public async Task TearDown()
    {
        try
        {
            if (firstRedis != null)
                await firstRedis.GetDatabase().KeyDeleteAsync(key);
        }
        finally
        {
            firstRedis?.Dispose();
            secondRedis?.Dispose();
        }
    }

    [TestCase("user-b", "Craft Hyperion")]
    [TestCase("user-a", "Mine Topaz")]
    public async Task OnlyOneConcurrentClaimWins(string competingUser, string competingMethod)
    {
        var expiresAt = DateTime.UtcNow.AddMinutes(5);
        var claims = await Task.WhenAll(
            first.Claim("user-a", "Craft Hyperion", expiresAt),
            second.Claim(competingUser, competingMethod, expiresAt));

        Assert.That(claims.Count(claimed => claimed), Is.EqualTo(1));
        var owners = await second.Owners();
        Assert.That(owners, Has.Count.EqualTo(1));
        Assert.That(owners[claims[0] ? "Craft Hyperion" : competingMethod], Is.EqualTo(claims[0] ? "user-a" : competingUser));
    }

    [Test]
    public async Task RenewsOnlyTheSameMethodAndAllowsAClaimAfterRelease()
    {
        const string method = "Craft Hyperion";
        var expiresAt = DateTime.UtcNow.AddMinutes(5);
        Assert.That(await first.Claim("user-a", method, expiresAt), Is.True);
        var renewedUntil = expiresAt.AddMinutes(5);
        Assert.That(await second.Claim("user-a", method, renewedUntil), Is.True);

        await second.Release("user-b");
        Assert.That((await first.Owners())["craft hyperion"], Is.EqualTo("user-a"));
        Assert.That(await first.Claim("user-b", method, expiresAt), Is.False);
        Assert.That(await second.Claim("user-a", "Mine Topaz", expiresAt), Is.False);
        var entry = (await firstRedis.GetDatabase().SortedSetRangeByRankWithScoresAsync(key)).Single();
        Assert.That(entry.Score, Is.EqualTo(new DateTimeOffset(renewedUntil).ToUnixTimeMilliseconds()));

        await second.Release("user-a");
        await second.Release("user-a");
        Assert.That(await first.Owners(), Is.Empty);
        Assert.That(await second.Claim("user-b", method, expiresAt), Is.True);
    }

    [Test]
    public async Task PublishesNewClaimsAndSuppressesRenewalNotifications()
    {
        const string method = "Craft Hyperion";
        var channel = RedisChannel.Literal(key.ToString());
        var messages = await secondRedis.GetSubscriber().SubscribeAsync(channel);
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        var expiresAt = DateTime.UtcNow.AddMinutes(5);

        Assert.That(await first.Claim("user-a", method, expiresAt), Is.True);
        Assert.That((await messages.ReadAsync(timeout.Token)).Message.ToString(), Is.EqualTo(method));

        Assert.That(await first.Claim("user-a", method, expiresAt.AddMinutes(5)), Is.True);
        await firstRedis.GetSubscriber().PublishAsync(channel, "sentinel");
        Assert.That((await messages.ReadAsync(timeout.Token)).Message.ToString(), Is.EqualTo("sentinel"));
    }

    [Test]
    public async Task ExpiredClaimsDoNotReserveTheUserOrTask()
    {
        const string method = "Craft Hyperion";
        var expiresAt = DateTime.UtcNow.AddMinutes(5);
        Assert.That(await first.Claim("user-a", method, DateTime.UtcNow.AddMinutes(-1)), Is.False);
        Assert.That(await first.Claim("user-a", method, expiresAt), Is.True);

        // Move the existing score into the past so the test does not depend on a timed sleep.
        var database = firstRedis.GetDatabase();
        var member = (await database.SortedSetRangeByRankAsync(key)).Single();
        await database.SortedSetAddAsync(key, member, 0);

        Assert.That(await second.Owners(), Is.Empty);
        Assert.That(await second.Claim("user-b", method, expiresAt), Is.True);
        Assert.That(await first.Claim("user-a", "Mine Topaz", expiresAt), Is.True);
        Assert.That(await database.SortedSetLengthAsync(key), Is.EqualTo(2));
    }
}
