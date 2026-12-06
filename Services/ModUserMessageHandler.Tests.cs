#if DEBUG
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class ModUserMessageHandlerTests
{
    private Mock<IMinecraftSocket> socket;
    private readonly List<Response> sent = new();
    private readonly List<string> executed = new();

    [SetUp]
    public void Setup()
    {
        sent.Clear();
        executed.Clear();
        socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.1");
        socket.SetupGet(s => s.SessionInfo).Returns(new SessionInfo { McUuid = "abc" });
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        socket.Setup(s => s.ExecuteCommand(It.IsAny<string>())).Callback<string>(executed.Add);
    }

    private static ModUserChannel.UserMessage Display() => new()
    {
        Kind = "display",
        Display = JObject.Parse("{\"id\":3,\"title\":\"t\",\"lines\":[{\"text\":\"a\",\"onClick\":\"/cofl bzorder 32 Enchanted Diamond\"}]}")
    };

    [Test]
    public void ExecuteRunsCommand()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, new() { Kind = "execute", Command = "/bz wheat" }).Should().BeTrue();
        executed.Should().Equal("/bz wheat");
    }

    [Test]
    public void ClosedSocketUnsubscribes()
    {
        socket.SetupGet(s => s.IsClosed).Returns(true);
        ModUserMessageHandler.HandleUserMessage(socket.Object, new() { Kind = "execute", Command = "/bz wheat" }).Should().BeFalse();
        executed.Should().BeEmpty();
    }

    [Test]
    public void UuidMismatchIgnored()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, new() { Kind = "execute", Command = "/bz wheat", MinecraftUuid = "other" }).Should().BeTrue();
        executed.Should().BeEmpty();
    }

    [Test]
    public void OverLongExecuteIgnored()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, new() { Kind = "execute", Command = "/" + new string('a', 120) });
        executed.Should().BeEmpty();
    }

    [Test]
    public void DisplaySkippedOnUnsupportedVersion()
    {
        socket.SetupGet(s => s.Version).Returns("1.5.0");
        ModUserMessageHandler.HandleUserMessage(socket.Object, Display());
        sent.Should().BeEmpty();
    }

    [Test]
    public void OtherSlotsBypassTheGuideSlot()
    {
        var message = Display();
        message.Display["id"] = 2;

        ModUserMessageHandler.HandleUserMessage(socket.Object, message);

        JsonConvert.DeserializeObject<InfoDisplay>(sent.Single().data).Id.Should().Be(2);
        socket.Object.SessionInfo.Guide.Should().BeNull("slot 2 never touches the arbiter");
    }

    [Test]
    public void IneligibleSessionsGetTheGoalDisplayForwardedWithoutAGuideSession()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, Display());

        socket.Object.SessionInfo.Guide.Should().BeNull();
        JsonConvert.DeserializeObject<InfoDisplay>(sent.Single().data).Id.Should().Be(3);
    }

    [Test]
    public void ASessionThatAlreadyHasAGuideKeepsRoutingTheGoalDisplayThroughTheSlot()
    {
        var slot = new GuideSlot(socket.Object, () => false);
        socket.Object.SessionInfo.Guide = new GuideSession(slot, new GuideRefresher(socket.Object, slot, () => null, () => false));

        ModUserMessageHandler.HandleUserMessage(socket.Object, Display());

        slot.HasGoals.Should().BeTrue();
        sent.Should().ContainSingle("not opted in, so the slot forwards it unchanged");
    }

    [Test]
    public void DisplaySentUnchangedOnNewerVersion()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, Display());
        var d = JsonConvert.DeserializeObject<InfoDisplay>(sent.Single().data);
        d.Lines[0].onClick.Should().Be("/cofl bzorder 32 Enchanted Diamond");
    }

    [TestCase(null, "abc", true)]
    [TestCase("0123456789abcdef0123456789abcdef", "01234567-89AB-CDEF-0123-456789ABCDEF", true)]
    [TestCase("0123456789abcdef0123456789abcdef", "11234567-89ab-cdef-0123-456789abcdef", false)]
    [TestCase("ABC", "abc", true)]
    [TestCase("other", "abc", false)]
    public void TheTargetAccountMatches_InEitherUuidForm(string target, string session, bool expected)
        => ModUserMessageHandler.IsForThisAccount(target, session).Should().Be(expected);

    [Test]
    public void FocusChanged_WithoutAGuideSession_DoesNothing()
    {
        ModUserMessageHandler.HandleUserMessage(socket.Object, new() { Kind = ModUserChannel.FocusChangedKind, Revision = 3 }).Should().BeTrue();

        sent.Should().BeEmpty();
        socket.Object.SessionInfo.Guide.Should().BeNull();
    }
}
#endif
