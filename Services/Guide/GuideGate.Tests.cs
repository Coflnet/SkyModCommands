using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class GuideGateTests
{
    private static Mock<IMinecraftSocket> Socket(string version, bool hidden)
    {
        var socket = new Mock<IMinecraftSocket>();
        var claims = new Mock<IMethodClaims>();
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string>());
        socket.Setup(s => s.GetService<IMethodClaims>()).Returns(claims.Object);
        socket.SetupGet(s => s.Version).Returns(version);
        socket.SetupGet(s => s.SessionInfo).Returns(new SessionInfo { McName = "Ekwav" });
        socket.SetupGet(s => s.Settings).Returns(new FlipSettings { ModSettings = new ModSettings { HideAdvisorDisplay = hidden } });
        return socket;
    }

    [Test]
    public void TheHideFlagTurnsTheDisplayOff()
    {
        GuideGate.IsHidden(Socket("2.0.0", true).Object).Should().BeTrue();
        GuideGate.IsHidden(Socket("2.0.0", false).Object).Should().BeFalse();
    }

    [Test]
    public void SessionsWithoutPremiumAreNeverActive()
    {
        GuideGate.IsActive(Socket("2.0.0", false).Object).Should().BeFalse("there is no tier manager yet");
    }

    [Test]
    public void OnlyVerifiedAccountsPassTheReadGate()
    {
        var socket = Socket("2.0.0", false);
        GuideGate.IsVerified(socket.Object).Should().BeFalse();

        socket.Object.SessionInfo.VerifiedMc = true;

        GuideGate.IsVerified(socket.Object).Should().BeTrue();
        socket.Object.SessionInfo.McName = "";
        GuideGate.IsVerified(socket.Object).Should().BeFalse();
    }

    [Test]
    public void ActivityOfInactiveSessionsCreatesNothing()
    {
        var socket = Socket("2.0.0", false).Object;

        GuideSession.NotifyActivity(socket, new ChatBatchCommand());

        socket.SessionInfo.Guide.Should().BeNull();
    }

    [Test]
    public void OnlyTheActivityCommandsTriggerARefresh()
    {
        GuideSession.IsActivityCommand(new ChatBatchCommand()).Should().BeTrue();
        GuideSession.IsActivityCommand(new UploadTabCommand()).Should().BeTrue();
        GuideSession.IsActivityCommand(new UploadScoreboardCommand()).Should().BeTrue();
        GuideSession.IsActivityCommand(new UpdatePurseCommand()).Should().BeTrue();
        GuideSession.IsActivityCommand(new UploadBazaarOrders()).Should().BeTrue();
        GuideSession.IsActivityCommand(new GoalCommand()).Should().BeFalse();
    }

    [TestCase(false, GuideChoice.Unset, false)]
    [TestCase(false, GuideChoice.On, true)]
    [TestCase(false, GuideChoice.Off, false)]
    [TestCase(false, null, false)]
    public void WhileOptInIsRequiredOnlyUsersWhoChoseItAreActive(bool defaultOn, GuideChoice? stored, bool expected)
        => GuideGate.IsOptedIn(defaultOn, stored).Should().Be(expected);

    [TestCase(true, GuideChoice.Unset, true)]
    [TestCase(true, GuideChoice.On, true)]
    [TestCase(true, GuideChoice.Off, false)]
    [TestCase(true, null, false)]
    public void WhenOnByDefaultOnlyUsersWhoOptedOutAreInactive(bool defaultOn, GuideChoice? stored, bool expected)
        => GuideGate.IsOptedIn(defaultOn, stored).Should().Be(expected);

    [Test]
    public void TheFirstRolloutIsOptIn() => GuideGate.DefaultOn.Should().BeFalse();

    private class FailingChoiceStore : IGuideChoiceStore
    {
        public int Loads;
        public Task<GuideChoice> LoadChoice()
        {
            Loads++;
            throw new InvalidOperationException("settings outage");
        }
        public Task SaveChoice(GuideChoice choice) => Task.CompletedTask;
    }

    private class FixedChoiceStore : IGuideChoiceStore
    {
        public Task<GuideChoice> LoadChoice() => Task.FromResult(GuideChoice.On);
        public Task SaveChoice(GuideChoice choice) => Task.CompletedTask;
    }

    [Test]
    public async Task ActivityBeforeTheChoiceLoadedRefreshesOnceItLoaded()
    {
        var api = new Mock<IRecommendationApi>();
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "k", Title = "t", Steps = new List<GuideStep>() } });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(new RecommendationPlan());
        var service = new RecommendationService(api.Object, NullLogger<RecommendationService>.Instance);
        var socket = Socket("2.0.0", false);
        socket.Setup(s => s.FormatPrice(It.IsAny<double>())).Returns<double>(p => p.ToString("N0"));
        GuideSession session = null;
        var slot = new GuideSlot(socket.Object, () => session.Choice == GuideChoice.On);
        var refresher = new GuideRefresher(socket.Object, slot, () => service, () => session.Choice == GuideChoice.On);
        session = new GuideSession(slot, refresher, new FixedChoiceStore());

        refresher.OnActivity().Should().BeFalse("the choice is not known yet");
        await session.EnsureChoiceLoaded();
        await refresher.Idle;

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    private (GuideSession session, GuideRefresher refresher, Mock<IRecommendationApi> api) WarmSession()
    {
        var api = new Mock<IRecommendationApi>();
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "k", Title = "t", Steps = new List<GuideStep>() } });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(new RecommendationPlan());
        var service = new RecommendationService(api.Object, NullLogger<RecommendationService>.Instance);
        var socket = Socket("2.0.0", false);
        socket.Setup(s => s.FormatPrice(It.IsAny<double>())).Returns<double>(p => p.ToString("N0"));
        GuideSession session = null;
        var slot = new GuideSlot(socket.Object, () => session.Choice == GuideChoice.On);
        var refresher = new GuideRefresher(socket.Object, slot, () => service, () => session.Choice == GuideChoice.On);
        session = new GuideSession(slot, refresher, new FixedChoiceStore());
        return (session, refresher, api);
    }

    [Test]
    public async Task WarmingOnConnectRefreshesOnceTheChoiceLoadedWithoutActivity()
    {
        var (session, refresher, api) = WarmSession();

        await session.Warm();
        await refresher.Idle;

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ActivityArrivingWithTheWarmupDoesNotRefreshTwice()
    {
        var (session, refresher, api) = WarmSession();

        var warm = session.Warm();
        refresher.OnActivity();
        await warm;
        refresher.OnActivity();
        await refresher.Idle;

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AFailureWhileApplyingTheLoadedChoiceDoesNotFaultTheLoad()
    {
        var (session, refresher, _) = WarmSession();
        var socket = Socket("2.0.0", false);
        socket.Setup(s => s.FormatPrice(It.IsAny<double>())).Returns<double>(p => p.ToString("N0"));
        socket.Setup(s => s.Send(It.IsAny<Response>())).Throws(new InvalidOperationException("socket closed"));
        var enabled = false;
        var slot = new GuideSlot(socket.Object, () => enabled);
        slot.SetAdvisor(GuideDisplayRenderer.Render(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "k", Title = "t", Steps = new List<GuideStep>() } }, p => p.ToString("N0")), "t");
        enabled = true;
        var failing = new GuideSession(slot, refresher, new FixedChoiceStore());

        Func<Task> load = () => failing.EnsureChoiceLoaded();

        await load.Should().NotThrowAsync();
    }

    [Test]
    public async Task WarmingASessionThatIsNotEligibleCreatesNothing()
    {
        var socket = Socket("2.0.0", false).Object;

        await GuideSession.WarmOnConnect(socket);

        socket.SessionInfo.Guide.Should().BeNull();
    }

    [Test]
    public async Task AChoiceReadDuringAnOutageBacksOffExponentially()
    {
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var failing = new FailingChoiceStore();
        var socket = Socket("2.0.0", false).Object;
        var slot = new GuideSlot(socket, () => false);
        var session = new GuideSession(slot, new GuideRefresher(socket, slot, () => null, () => false), failing, clock: () => now);

        await session.EnsureChoiceLoaded();
        await session.EnsureChoiceLoaded();
        failing.Loads.Should().Be(1, "waiting for the first minute");
        now = now.AddMinutes(1);
        await session.EnsureChoiceLoaded();
        failing.Loads.Should().Be(2);
        now = now.AddMinutes(1.5);
        await session.EnsureChoiceLoaded();
        failing.Loads.Should().Be(2, "the second wait is two minutes");
        now = now.AddMinutes(1);
        await session.EnsureChoiceLoaded();
        failing.Loads.Should().Be(3);
        session.Choice.Should().BeNull("a failed read keeps the advisor off");
    }

    [Test]
    public void TheChoiceBackoffGrowsToThirtyMinutes()
    {
        var backoff = new GuideSession(null, null).ChoiceBackoff;
        var now = DateTime.UtcNow;
        for (var i = 0; i < 10; i++)
            backoff.Failed(now);

        backoff.Current.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Test]
    public async Task TheStoreReadsAgainWhenTheAccountChanges()
    {
        var user = "1";
        var reads = new List<string>();
        var socket = Socket("2.0.0", false);
        socket.SetupGet(s => s.UserId).Returns(() => user);
        var store = new SettingsGuideSourceStore(socket.Object,
            id => { reads.Add(id); return Task.FromResult(new SettingsGuideSourceStore.Stored { Advisor = id == "1" ? "On" : "Off" }); },
            (_, _) => Task.CompletedTask);

        (await store.LoadChoice()).Should().Be(GuideChoice.On);
        (await store.LoadChoice()).Should().Be(GuideChoice.On);
        user = "2";
        (await store.LoadChoice()).Should().Be(GuideChoice.Off);

        reads.Should().Equal("1", "2");
    }

    [Test]
    public async Task TheStoreDoesNotCacheAFailedUserIdLookup()
    {
        var loggedIn = false;
        var reads = 0;
        var socket = Socket("2.0.0", false);
        socket.SetupGet(s => s.UserId).Returns(() => loggedIn ? "1" : throw new NoLoginException());
        var store = new SettingsGuideSourceStore(socket.Object,
            _ => { reads++; return Task.FromResult(new SettingsGuideSourceStore.Stored { Advisor = "On" }); },
            (_, _) => Task.CompletedTask);

        var early = () => store.LoadChoice();
        await early.Should().ThrowAsync<NoLoginException>();
        loggedIn = true;

        (await store.LoadChoice()).Should().Be(GuideChoice.On);
        reads.Should().Be(1);
    }
}
