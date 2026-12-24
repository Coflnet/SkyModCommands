using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Tests;

public class WinterSaleReminderTests
{
    private static readonly DateTime DuringSale = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
    private const string SaleUrl = "https://sky.coflnet.com/premium?code=winter&mtm_campaign=winter-sale-mod";
    private Mock<IMinecraftSocket> socket;
    private List<(string Text, string Url)> sent;
    private List<TimeSpan> delays;
    private DateTime now;

    [SetUp]
    public void Setup()
    {
        now = DuringSale;
        sent = [];
        delays = [];
        socket = new Mock<IMinecraftSocket>();
        socket.Setup(s => s.SendMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string text, string url, string _) => sent.Add((text, url)));
    }

    private WinterSaleReminder Create(AccountTier tier, double roll = 0) => new(socket.Object, () => Task.FromResult(tier))
    {
        UtcNow = () => now,
        Roll = () => roll,
        Delay = (delay, _) =>
        {
            delays.Add(delay);
            now += delay;
            return Task.CompletedTask;
        }
    };

    [TestCase(0)]
    [TestCase(0.99)]
    public async Task FreeUsersAlwaysGetTheSaleOnce(double roll)
    {
        await Create(AccountTier.NONE, roll).Run(CancellationToken.None);

        sent.Should().ContainSingle();
        sent[0].Text.Should().Contain("Winter sale").And.Contain("50% off");
        sent[0].Url.Should().Be(SaleUrl);
    }

    [TestCase(AccountTier.STARTER_PREMIUM)]
    [TestCase(AccountTier.PREMIUM)]
    [TestCase(AccountTier.PREMIUM_PLUS)]
    [TestCase(AccountTier.SUPER_PREMIUM)]
    public async Task PaidTiersGetNothing(AccountTier tier)
    {
        await Create(tier).Run(CancellationToken.None);

        sent.Should().BeEmpty();
    }

    [TestCase(0, 5)]
    [TestCase(0.5, 17.5)]
    [TestCase(1, 30)]
    public async Task WaitsFiveToThirtyMinutes(double roll, double expectedMinutes)
    {
        await Create(AccountTier.NONE, roll).Run(CancellationToken.None);

        delays.Should().Equal(TimeSpan.FromMinutes(expectedMinutes));
    }

    [TestCase("2027-01-05T23:00:00Z", 1)]
    [TestCase("2027-01-05T23:58:00Z", 0, Description = "ends while waiting")]
    [TestCase("2027-01-06T00:00:00Z", 0)]
    public async Task StopsAfterJanuaryFifth(string connectedAt, int expected)
    {
        now = DateTimeOffset.Parse(connectedAt).UtcDateTime;

        await Create(AccountTier.NONE).Run(CancellationToken.None);

        sent.Should().HaveCount(expected);
    }

    [Test]
    public async Task DisconnectingWhileWaitingSendsNothing()
    {
        using var session = new CancellationTokenSource();
        var reminder = new WinterSaleReminder(socket.Object, () => Task.FromResult(AccountTier.NONE)) { UtcNow = () => now };
        var run = reminder.Run(session.Token);
        run.IsCompleted.Should().BeFalse();

        session.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        sent.Should().BeEmpty();
    }

    [Test]
    public async Task ClosedSocketGetsNothing()
    {
        socket.Setup(s => s.IsClosed).Returns(true);

        await Create(AccountTier.NONE).Run(CancellationToken.None);

        sent.Should().BeEmpty();
    }
}
