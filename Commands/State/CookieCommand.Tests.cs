using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class CookieCommandTests
{
    [Test]
    public async Task ActiveCookieShowsRemainingTime()
    {
        var messages = await Run(DateTime.UtcNow.AddHours(5));
        Assert.That(messages, Has.Some.Contains("Your cookie expires in"));
    }

    [Test]
    public async Task ExpiredCookieIsReportedInactive()
    {
        var messages = await Run(DateTime.UtcNow.AddHours(-5));
        Assert.That(messages, Has.Some.Contains("don't have an active cookie"));
    }

    [Test]
    public async Task UnknownCookieAsksToOpenMenu()
    {
        var messages = await Run(default);
        Assert.That(messages, Has.Some.Contains("open the SkyBlock menu"));
    }

    [Test]
    public void ClaimedVerifiedAccountGetsNoDataWithoutVerification()
    {
        // anyone can connect with ?player=<victim>, the victim verified their account so the claim isn't enough
        var api = new Mock<IPlayerStateApi>();
        var connect = new Mock<McConnect.Api.IConnectApi>();
        connect.Setup(c => c.ConnectMinecraftMcUuidGetAsync(Uuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McConnect.Model.User { ExternalId = "5" });
        var socket = new CaptureSocket(api.Object, new PlayerDataAccess(connect.Object));
        socket.SessionInfo.McUuid = Uuid;
        socket.SessionInfo.McName = "Victim";

        var e = Assert.ThrowsAsync<Core.CoflnetException>(() => new CookieCommand().Execute(socket, "\"\""));

        Assert.That(e!.Slug, Is.EqualTo("not_verified"));
        api.VerifyNoOtherCalls();
    }

    private const string Uuid = "11112222333344445555666677778888";

    private static async Task<List<string>> Run(DateTime expires)
    {
        var api = new Mock<IPlayerStateApi>();
        api.Setup(a => a.PlayerStatePlayerIdExtractedGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExtractedInfo { BoosterCookieExpires = expires });
        var socket = new CaptureSocket(api.Object, new PlayerDataAccess(Mock.Of<McConnect.Api.IConnectApi>()));
        socket.SessionInfo.McUuid = Uuid;
        socket.SessionInfo.VerifiedMc = true;
        await new CookieCommand().Execute(socket, "\"\"");
        return socket.Messages;
    }

    private class CaptureSocket(IPlayerStateApi api, PlayerDataAccess access) : MinecraftSocket
    {
        public List<string> Messages { get; } = new();
        public override T GetService<T>() => api as T ?? access as T ?? Mock.Of<T>();
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            Messages.AddRange(creation(new SocketDialogBuilder(this)).Build().Select(p => p.text));
        }
    }
}
