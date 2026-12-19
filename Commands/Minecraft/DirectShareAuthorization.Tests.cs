using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Api;
using User = Coflnet.Sky.McConnect.Model.User;
using Item = Coflnet.Sky.PlayerState.Client.Model.Item;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class DirectShareAuthorizationTests
{
    [TestCase(null, false)]
    [TestCase("0", false)]
    [TestCase("5", false)]
    [TestCase("5", true)]
    public void DirectSharesRequireAVerifiedLinkForTheSessionPlayer(string userId, bool verifiedOtherPlayer)
    {
        var connect = new Mock<IConnectApi>();
        connect.Setup(api => api.ConnectUserUserIdGetAsync("5", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                ExternalId = "5",
                Accounts = [new() { AccountUuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Verified = verifiedOtherPlayer }]
            });
        var socket = new TestSocket(userId, connect.Object);
        socket.SessionInfo.McUuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        var item = Assert.ThrowsAsync<CoflnetException>(() => new TestItemShare().Send(socket));
        var lore = Assert.ThrowsAsync<CoflnetException>(() => new TestLoreShare().Send(socket));

        Assert.Multiple(() =>
        {
            Assert.That(item.Slug, Is.EqualTo("not_verified"));
            Assert.That(lore.Slug, Is.EqualTo("not_verified"));
        });
    }

    private sealed class TestSocket : MinecraftSocket
    {
        private readonly IConnectApi connect;
        public TestSocket(string userId, IConnectApi connect)
        {
            this.connect = connect;
            sessionLifesycle = new ModSessionLifesycle(this) { UserId = SelfUpdatingValue<string>.CreateNoUpdate(userId) };
        }
        public override T GetService<T>() => connect as T ?? Mock.Of<T>();
    }

    private sealed class TestItemShare : ShareItemCommand
    {
        internal Task Send(MinecraftSocket socket) => SelectedItem(socket, "SyntheticPlayer", new Item());
    }

    private sealed class TestLoreShare : ShareLoreCommand
    {
        internal Task Send(MinecraftSocket socket) => SendTo(socket, "SyntheticPlayer");
    }
}
