using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Tutorials;

public class SessionTipTests
{
    private Mock<IMinecraftSocket> socket;
    private HashSet<string> understood;
    private List<ChatPart[]> sent;
    private List<TimeSpan> delays;

    [SetUp]
    public void Setup()
    {
        understood = [];
        sent = [];
        delays = [];
        var tutorials = new TutorialService(_ => Task.FromResult(SelfUpdatingValue<HashSet<string>>.CreateNoUpdate(understood)));
        socket = new Mock<IMinecraftSocket>();
        socket.Setup(s => s.SessionInfo).Returns(new SessionInfo());
        socket.Setup(s => s.AccountInfo).Returns(new AccountInfo { UserId = "1" });
        socket.Setup(s => s.GetService<ITutorialService>()).Returns(tutorials);
        socket.Setup(s => s.Dialog(It.IsAny<Func<SocketDialogBuilder, DialogBuilder>>()))
            .Callback((Func<SocketDialogBuilder, DialogBuilder> creation) => sent.Add(creation(new SocketDialogBuilder(null))));
    }

    private SessionTip Create(int roll) => new(socket.Object)
    {
        Roll = _ => roll,
        Delay = (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        }
    };

    [TestCase(0, "/cofl set", "SettingsTip")]
    [TestCase(1, "/cofl task", "TaskTip")]
    [TestCase(2, "https://discord.gg/wvKXfTgCfb", "FeedbackTip")]
    [TestCase(3, "/cofl help commands", "CommandsTip")]
    public async Task ShowsOneTipAfterFiveMinutes(int roll, string onClick, string name)
    {
        await Create(roll).Run(CancellationToken.None);

        delays.Should().Equal(TimeSpan.FromMinutes(5));
        sent.Should().ContainSingle();
        sent[0].Should().ContainSingle(p => p.onClick == onClick);
        sent[0].Should().ContainSingle(p => p.onClick == "/cofl tutorial " + name, "it can be hidden for good");
    }

    [Test]
    public async Task UnderstoodTipIsNotShownAgain()
    {
        understood.Add("SettingsTip");

        await Create(0).Run(CancellationToken.None);

        sent.Should().BeEmpty();
    }

    [Test]
    public async Task ClosedSocketGetsNothing()
    {
        socket.Setup(s => s.IsClosed).Returns(true);

        await Create(0).Run(CancellationToken.None);

        sent.Should().BeEmpty();
    }

    [Test]
    public async Task DisconnectingWhileWaitingSendsNothing()
    {
        using var session = new CancellationTokenSource();
        var run = new SessionTip(socket.Object).Run(session.Token);
        run.IsCompleted.Should().BeFalse();

        session.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        sent.Should().BeEmpty();
    }
}
