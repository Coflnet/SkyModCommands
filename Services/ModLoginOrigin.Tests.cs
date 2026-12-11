using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

public class ModLoginOriginTests
{
    [TestCase("::ffff:10.0.0.2", "::ffff:192.0.2.1", "192.0.2.1")]
    [TestCase("10.0.0.2", "2001:db8::1", "2001:db8::1")]
    [TestCase("10.0.1.1", "192.0.2.1", null)]
    [TestCase("10.0.0.2", "192.0.2.1,192.0.2.2", null)]
    [TestCase("10.0.0.2", null, null)]
    public void UsesOnlyTheAddressSetByTheTrustedIngress(string peer, string header, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["MOD_LOGIN_TRUSTED_PROXIES"] = "10.0.0.0/24"
        }).Build();
        Assert.That(ModLoginOrigin.Resolve(config, IPAddress.Parse(peer), name => name == "CF-Connecting-IP" ? header : null), Is.EqualTo(expected));
    }

    [TestCase("::ffff:127.0.0.1", "192.0.2.1")]
    [TestCase("192.0.2.2", null)]
    public async Task OnlyTheDiscoveredGatewayMaySupplyTheCloudflareHeader(string peer, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["MOD_LOGIN_CLOUDFLARE_GATEWAY_DNS"] = "localhost"
        }).Build();
        var address = await ModLoginOrigin.ResolveAsync(config, IPAddress.Parse(peer), name => name == "CF-Connecting-IP" ? "192.0.2.1" : null);
        Assert.That(address, Is.EqualTo(expected));
    }

    [Test]
    public async Task OnlyTheSameLoginAndIpCanSkipConfirmation()
    {
        var login = Guid.NewGuid();
        var db = new Mock<IDatabase>();
        db.Setup(d => d.StringGetAsync((RedisKey)$"mod-login-origin:conn:{login:N}", CommandFlags.None))
            .ReturnsAsync((RedisValue)"192.0.2.1");
        Assert.That(await ModLoginOrigin.Matches(db.Object, "conn", login, "192.0.2.1"), Is.True);
        Assert.That(await ModLoginOrigin.Matches(db.Object, "conn", login, "192.0.2.2"), Is.False);
        Assert.That(await ModLoginOrigin.Matches(db.Object, "other", login, "192.0.2.1"), Is.False);
        Assert.That(await ModLoginOrigin.Matches(db.Object, "conn", Guid.NewGuid(), "192.0.2.1"), Is.False);
        Assert.That(await ModLoginOrigin.Matches(db.Object, "conn", null, "192.0.2.1"), Is.False);
        Assert.That(await ModLoginOrigin.Matches(db.Object, "conn", login, null), Is.False);
    }
}
