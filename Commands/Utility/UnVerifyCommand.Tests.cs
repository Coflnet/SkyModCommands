using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.FlipTracker.Client.Model;
using Coflnet.Sky.McConnect.Api;
using Coflnet.Sky.McConnect.Model;
using Coflnet.Sky.ModCommands.Dialogs;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class UnVerifyCommandTests
{
    private const string OwnerId = "101";
    private const string RecentUserId = "202";
    private const string MinecraftId = "84cbad234680440d8467ca35746e301a";

    [TestCase(null)]
    [TestCase("0")]
    public async Task SignedOutSessionsDoNotRequestLinks(string userId)
    {
        var connectApi = new Mock<IConnectApi>(MockBehavior.Strict);
        var socket = new TestSocket(userId, connectApi.Object);

        await new UnVerifyCommand().Execute(socket, "\"SyntheticPlayer\"");

        Assert.That(socket.Messages, Has.Some.Contains("Sign in"));
        Assert.That(socket.PlayerLookups, Is.Zero);
        connectApi.VerifyNoOtherCalls();
    }

    [TestCase(false, 40, "not verified")]
    [TestCase(true, 10, "last 30 days")]
    public async Task RequiresAnInactiveVerifiedLink(bool verified, int days, string expectedMessage)
    {
        var connectApi = new Mock<IConnectApi>(MockBehavior.Strict);
        SetOwnerLink(connectApi, verified, days);
        var socket = new TestSocket(OwnerId, connectApi.Object);
        socket.SessionInfo.MinecraftUuids.Add(MinecraftId);
        socket.SessionInfo.VerifiedMc = true;

        await new UnVerifyCommand().Execute(socket, "\"SyntheticPlayer\"");

        Assert.That(socket.Messages, Has.Some.Contains(expectedMessage));
        connectApi.Verify(api => api.ConnectUserUserIdGetAsync(OwnerId, 0, It.IsAny<CancellationToken>()), Times.Once);
        connectApi.VerifyNoOtherCalls();
    }

    [TestCase(6, false, false)]
    [TestCase(10, true, false)]
    [TestCase(10, false, true)]
    public async Task OnlyUnlinksTheSignedInOwnersRecord(int premiumDays, bool blacklisted, bool expectedRemoval)
    {
        var connectApi = new Mock<IConnectApi>(MockBehavior.Strict);
        SetOwnerLink(connectApi, true, 40);
        connectApi.Setup(api => api.ConnectMinecraftMcUuidGetAsync(MinecraftId, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User { ExternalId = RecentUserId });
        connectApi.Setup(api => api.ConnectUserUserIdMcUuidDeleteAsync(OwnerId, MinecraftId, 0, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var tracking = new Mock<IFlipTrackingService>();
        var status = new SpeedCompResult { BadIds = blacklisted ? [MinecraftId] : [] };
        tracking.Setup(api => api.GetSpeedComp(It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { MinecraftId })), 0))
            .ReturnsAsync(status);
        var payments = new Mock<IAsynchronousClient>(MockBehavior.Strict);
        payments.Setup(api => api.PostAsync<DateTime>(It.IsAny<string>(),
                It.Is<RequestOptions>(options => Equals(options.PathParameters["userId"], RecentUserId)),
                It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResponse<DateTime>(HttpStatusCode.OK, DateTime.UtcNow.AddDays(premiumDays)));
        var premium = new PremiumService(new UserApi(Mock.Of<ISynchronousClient>(), payments.Object, new Configuration()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["PRODUCTS:PREMIUM"] = "premium",
                ["PRODUCTS:TEST_PREMIUM"] = "test-premium",
                ["PRODUCTS:PREMIUM_PLUS"] = "premium_plus",
                ["PRODUCTS:STARTER_PREMIUM"] = "starter_premium",
                ["PRODUCTS:PRE_API"] = "pre_api"
            }).Build());
        var socket = new TestSocket(OwnerId, connectApi.Object, tracking.Object, premium);
        socket.SessionInfo.MinecraftUuids.Add(MinecraftId);

        await new UnVerifyCommand().Execute(socket, "\"SyntheticPlayer\"");

        connectApi.Verify(api => api.ConnectUserUserIdMcUuidDeleteAsync(It.IsAny<string>(), It.IsAny<string>(), 0, It.IsAny<CancellationToken>()),
            expectedRemoval ? Times.Once() : Times.Never());
        Assert.That(socket.SessionInfo.MinecraftUuids.Contains(MinecraftId), Is.EqualTo(!expectedRemoval));
        Assert.That(socket.Messages, Has.Some.Contains(expectedRemoval ? "Account unverified" : blacklisted ? "blacklisted" : "seven days"));
    }

    private static void SetOwnerLink(Mock<IConnectApi> api, bool verified, int days)
    {
        api.Setup(service => service.ConnectUserUserIdGetAsync(OwnerId, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                ExternalId = OwnerId,
                Accounts = [new() { AccountUuid = MinecraftId, Verified = verified, LastRequestedAt = DateTime.UtcNow.AddDays(-days) }]
            });
    }

    private sealed class TestSocket : MinecraftSocket
    {
        private readonly IConnectApi connectApi;
        private readonly IFlipTrackingService tracking;
        private readonly PremiumService premium;
        public List<string> Messages { get; } = new();
        public int PlayerLookups { get; private set; }

        public TestSocket(string userId, IConnectApi connectApi, IFlipTrackingService tracking = null, PremiumService premium = null)
        {
            this.connectApi = connectApi;
            this.tracking = tracking;
            this.premium = premium;
            sessionLifesycle = new ModSessionLifesycle(this) { UserId = SelfUpdatingValue<string>.CreateNoUpdate(userId) };
        }

        public override T GetService<T>() => connectApi as T ?? tracking as T ?? premium as T ?? Mock.Of<T>();

        public override Task<string> GetPlayerUuid(string name, bool blockError = false)
        {
            PlayerLookups++;
            return Task.FromResult(MinecraftId);
        }

        public override void SendMessage(string text, string click = null, string hover = null) => Messages.Add(text);

        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation) =>
            Messages.AddRange(creation(new SocketDialogBuilder(this)).Build().Select(part => part.text));
    }
}
