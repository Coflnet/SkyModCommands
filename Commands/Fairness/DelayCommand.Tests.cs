using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.ModCommands.Tests;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class DelayCommandTests
{
    private static readonly TimeSpan Delayed = TimeSpan.FromSeconds(1);

    [Test]
    public void NoticeIsHiddenWithoutCountedFlips()
    {
        Assert.That(DelayCommand.GetExemptionNotice(0, 0, Delayed), Is.Null);
    }

    [Test]
    public void NoticeIsHiddenWhenNotDelayed()
    {
        Assert.That(DelayCommand.GetExemptionNotice(3, 12, TimeSpan.Zero), Is.Null);
    }

    [Test]
    public void NoticeShowsColouredCountsAndText()
    {
        var notice = DelayCommand.GetExemptionNotice(3, 12, Delayed);

        Assert.That(notice, Does.Contain($"{McColorCodes.AQUA}3"));
        Assert.That(notice, Does.Contain($"{McColorCodes.AQUA}12"));
        Assert.That(notice, Does.EndWith($"{McColorCodes.AQUA}3{McCommand.DEFAULT_COLOR} of the {McColorCodes.AQUA}12{McCommand.DEFAULT_COLOR} flips had no delay"));
        Assert.That(notice, Does.Not.Contain("0.33"));
        Assert.That(notice, Does.Not.Contain(MinecraftSocket.COFLNET));
    }

    [Test]
    public void HoverExplainsTheCounts()
    {
        Assert.That(DelayCommand.ExemptionNoticeHover, Is.Not.Empty);
        Assert.That(DelayCommand.ExemptionNoticeHover, Does.Contain("sent without delay because they are known to be macroed so there is no point in delaying them."));
    }

    [Test]
    public void NoticeIsHiddenWhenNoneWereExempt()
    {
        Assert.That(DelayCommand.GetExemptionNotice(0, 5, Delayed), Is.Null);
    }

    [Test]
    public void SessionIsOnlyProxySessionAfterProxySyncRegistered()
    {
        var socket = new ModSessionLifesycleTests.TestSocket();

        Assert.That(socket.IsProxySession, Is.False);
        socket.TryRegisterProxySync();
        Assert.That(socket.IsProxySession, Is.True);
    }

    private const string Counts = "{\"exempt\":3,\"total\":12}";

    [TestCase(true, Counts, 5, 20)]
    [TestCase(true, "{\"exempt\":0,\"total\":0}", 2, 8)]
    [TestCase(true, "{\"exempt\":0,\"total\":12}", 2, 20)]
    [TestCase(false, "{\"exempt\":500,\"total\":900}", 2, 8, TestName = "DirectSessionIgnoresClientSuppliedProxyCounts")]
    public async Task DelayedReplyIncludesOneInlineNotice(bool proxy, string data, int exempt, int total)
    {
        var socket = await Execute(data, proxy);

        var reply = socket.Messages.First();
        Assert.That(reply[^2].text, Does.Contain("currently delayed by"));
        Assert.That(reply[^1].text, Is.EqualTo(" " + DelayCommand.GetExemptionNotice(exempt, total, Delayed)));
        Assert.That(reply[^1].hover, Is.EqualTo(DelayCommand.ExemptionNoticeHover));
        Assert.That(socket.Messages.SelectMany(m => m).Count(p => p.text.Contains("flips had no delay")), Is.EqualTo(1));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("\"\"")]
    [TestCase("invalid")]
    [TestCase("{\"exempt\":1}")]
    [TestCase("{\"total\":4}")]
    [TestCase("{\"exempt\":-1,\"total\":4}")]
    [TestCase("{\"exempt\":3,\"total\":2}")]
    [TestCase("{\"exempt\":1.5,\"total\":4}")]
    [TestCase("{\"exempt\":99999999999,\"total\":1}")]
    public async Task MissingOrMalformedProxyCountsKeepTheOldReply(string data)
    {
        var socket = await Execute(data);

        var reply = socket.Messages.First();
        Assert.That(reply.Last().text, Does.Contain("currently delayed by"));
        Assert.That(socket.Messages.SelectMany(m => m).Select(p => p.text), Has.None.Contains("flips had no delay"));
    }

    [TestCase(0, false, "not delayed")]
    [TestCase(12, false, "solve a captcha")]
    [TestCase(1, true, "don't have flips enabled")]
    public async Task OtherRepliesNeverShowExemptions(int seconds, bool disabled, string expected)
    {
        var socket = await Execute(Counts, seconds: seconds, disabled: disabled);

        var text = socket.Messages.SelectMany(m => m).Select(p => p.text);
        Assert.That(text, Has.Some.Contains(expected));
        Assert.That(text, Has.None.Contains("flips had no delay"));
    }

    private static async Task<DelaySocket> Execute(string data, bool proxy = true, int seconds = 1, bool disabled = false)
    {
        var socket = new DelaySocket();
        using var session = new ModSessionLifesycle(socket)
        {
            UserId = SelfUpdatingValue<string>.CreateNoUpdate("1"),
            TierManager = Mock.Of<IAccountTierManager>(),
            DelayHandler = Mock.Of<IDelayHandler>(h => h.CurrentDelay == TimeSpan.FromSeconds(seconds))
        };
        socket.SetLifecycle(session);
        socket.SessionInfo.SessionTier = AccountTier.PREMIUM_PLUS;
        socket.SessionInfo.IsIronman = disabled;
        session.FlipProcessor.CountFlips(8, 2);
        if (proxy)
            socket.TryRegisterProxySync();

        await new DelayCommand().Execute(socket, data);
        return socket;
    }

    private class DelaySocket : ModSessionLifesycleTests.TestSocket
    {
        private readonly ITutorialService tutorials = Mock.Of<ITutorialService>();
        public override T GetService<T>() => tutorials as T;
        public override void SendMessage(string text, string clickAction, string hoverText)
            => SendMessage(new ChatPart(text, clickAction, hoverText));
    }
}
