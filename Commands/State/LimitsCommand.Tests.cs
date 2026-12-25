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

public class LimitsCommandTests
{
    [Test]
    public async Task ShowsCoinsSpentOnTheAuctionHouse()
    {
        var api = new Mock<IPlayerStateApi>();
        // the counters are stored in tenths of a coin
        api.Setup(a => a.PlayerStatePlayerIdLimitsGetAsync("Tester", It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CoinCounter { TradeSent = 10, NpcSold = 20, AuctionBidded = 9_700_000_000 });
        var socket = new CaptureSocket(api.Object, new PlayerDataAccess(Mock.Of<McConnect.Api.IConnectApi>()));
        socket.SessionInfo.McName = "Tester";
        socket.SessionInfo.McUuid = "11112222333344445555666677778888";
        socket.SessionInfo.VerifiedMc = true;

        await new LimitsCommand().Execute(socket, "\"\"");

        Assert.That(socket.Messages, Has.Some.Contains("spent on the auction house 970000000 coins"));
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
