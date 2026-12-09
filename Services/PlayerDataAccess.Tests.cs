using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Moq;
using NUnit.Framework;
using McUser = Coflnet.Sky.McConnect.Model.User;
using McAccount = Coflnet.Sky.McConnect.Model.MinecraftUuid;

namespace Coflnet.Sky.ModCommands.Services;

public class PlayerDataAccessTests
{
    private const string VictimUuid = "0123456789abcdef0123456789abcdef";
    private Mock<McConnect.Api.IConnectApi> connectApi = null!;
    private Mock<IMinecraftSocket> socket = null!;
    private SessionInfo session = null!;
    private PlayerDataAccess access = null!;

    [SetUp]
    public void Setup()
    {
        connectApi = new Mock<McConnect.Api.IConnectApi>();
        session = new SessionInfo() { McUuid = VictimUuid, McName = "Victim" };
        socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.SessionInfo).Returns(session);
        socket.SetupGet(s => s.UserId).Throws(new NoLoginException());
        access = new PlayerDataAccess(connectApi.Object);
    }

    private void VerifiedBy(string uuid, string ownerUserId)
    {
        connectApi.Setup(c => c.ConnectMinecraftMcUuidGetAsync(uuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McUser() { ExternalId = ownerUserId, Accounts = new() { new McAccount() { AccountUuid = uuid, Verified = true } } });
    }

    private void NotVerified(string uuid)
    {
        connectApi.Setup(c => c.ConnectMinecraftMcUuidGetAsync(uuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((McUser)null!);
    }

    private void LoggedInWith(string userId, params McAccount[] accounts)
    {
        socket.SetupGet(s => s.UserId).Returns(userId);
        connectApi.Setup(c => c.ConnectUserUserIdGetAsync(userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McUser() { ExternalId = userId, Accounts = new List<McAccount>(accounts) });
    }

    [Test]
    public async Task AnonymousClaimOfVerifiedAccountIsDenied()
    {
        VerifiedBy(VictimUuid, "5");
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
        var e = Assert.ThrowsAsync<CoflnetException>(() => access.EnsureCanReadOwn(socket.Object));
        Assert.That(e!.Slug, Is.EqualTo("not_verified"));
    }

    [Test]
    public async Task AccountNobodyVerifiedIsReadableWithoutLogin()
    {
        NotVerified(VictimUuid);
        Assert.That(await access.CanReadOwn(socket.Object), Is.True);
    }

    [Test]
    public async Task NotFoundDenies()
    {
        // the route answers "nobody verified" with an empty 204, a 404 means broken routing
        connectApi.Setup(c => c.ConnectMinecraftMcUuidGetAsync(VictimUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new McConnect.Client.ApiException(404, "not found"));
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
    }

    [Test]
    public async Task VerifiedConnectionNeedsNoLookup()
    {
        session.VerifiedMc = true;
        Assert.That(await access.CanReadOwn(socket.Object), Is.True);
        connectApi.VerifyNoOtherCalls();
    }

    [Test]
    public async Task OtherUserThatVerifiedTheSameAccountMayRead()
    {
        // McConnect only reports one owner, a second email that verified the account too must still pass
        VerifiedBy(VictimUuid, "5");
        LoggedInWith("7", new McAccount() { AccountUuid = VictimUuid, Verified = true });
        Assert.That(await access.CanReadOwn(socket.Object), Is.True);
    }

    [Test]
    public async Task LoggedInUserWithoutVerifiedLinkIsDenied()
    {
        VerifiedBy(VictimUuid, "5");
        LoggedInWith("7", new McAccount() { AccountUuid = VictimUuid, Verified = false },
                          new McAccount() { AccountUuid = "fedcba9876543210fedcba9876543210", Verified = true });
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
    }

    /// <summary>
    /// "nobody verified" relies on the generated client turning McConnects empty 204 into null
    /// and every error status into an exception, checked against the real client
    /// </summary>
    [TestCase(204, true)]
    [TestCase(404, false)]
    [TestCase(500, false)]
    public async Task RealClientStatusHandling(int status, bool readable)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = status;
            context.Response.Close();
            return context.Request.Url!.AbsolutePath;
        });
        var realAccess = new PlayerDataAccess(new McConnect.Api.ConnectApi($"http://127.0.0.1:{port}"));

        Assert.That(await realAccess.CanReadOwn(socket.Object), Is.EqualTo(readable));
        Assert.That(await serve, Is.EqualTo($"/connect/minecraft/{VictimUuid}").IgnoreCase);
    }

    [Test]
    public async Task McConnectFailureDenies()
    {
        connectApi.Setup(c => c.ConnectMinecraftMcUuidGetAsync(VictimUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new McConnect.Client.ApiException(500, "down"));
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
    }

    [TestCase("0123456789ABCDEF0123456789ABCDEF")]
    [TestCase("01234567-89ab-cdef-0123-456789abcdef")]
    public async Task NonCanonicalUuidClaimIsLookedUpCanonical(string claimed)
    {
        session.McUuid = claimed;
        VerifiedBy(VictimUuid, "5");
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not a uuid")]
    public async Task UnparsableUuidIsDenied(string claimed)
    {
        session.McUuid = claimed;
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
        connectApi.VerifyNoOtherCalls();
    }

    [Test]
    public async Task UnresolvedNameIsDenied()
    {
        // GetPlayerName returns "unknown" for an uuid it can't resolve, name keyed lookups would read that player
        session.McName = "unknown";
        NotVerified(VictimUuid);
        Assert.That(await access.CanReadOwn(socket.Object), Is.False);
    }

    [Test]
    public async Task OtherPlayerVerifiedByCallerIsReadable()
    {
        var alt = "fedcba9876543210fedcba9876543210";
        session.VerifiedMc = true;
        VerifiedBy(alt, "7");
        LoggedInWith("7", new McAccount() { AccountUuid = alt, Verified = true });
        Assert.That(await access.CanRead(socket.Object, alt), Is.True);
    }

    [Test]
    public async Task OtherPlayerVerifiedBySomeoneElseIsNotReadableEvenWhenVerified()
    {
        var other = "fedcba9876543210fedcba9876543210";
        session.VerifiedMc = true;
        VerifiedBy(other, "5");
        LoggedInWith("7", new McAccount() { AccountUuid = VictimUuid, Verified = true });
        Assert.That(await access.CanRead(socket.Object, other), Is.False);
    }
}
