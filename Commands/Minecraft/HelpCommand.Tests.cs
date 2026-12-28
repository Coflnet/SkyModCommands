using System.Collections.Generic;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class HelpCommandTests
{
    [Test]
    public void SentCommandListContainsShareItem()
    {
        var socket = new TestSocket();

        HelpCommand.SendCommandList(socket);

        var commands = JsonConvert.DeserializeObject<Dictionary<string, string>>(socket.Sent.data);
        Assert.That(commands, Contains.Key("shareitem"));
        Assert.That(commands["shareitem"], Does.Contain("/cofl shareitem <player>"));
    }

    private sealed class TestSocket : MinecraftSocket
    {
        public Response Sent;
        public override void Send(Response response) => Sent = response;
    }
}
