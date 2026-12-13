using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class GuideRefresherTests
{
    private readonly List<Response> sent = new();
    private Mock<IRecommendationApi> api;
    private GuideRefresher refresher;
    private DateTime now;
    private bool active;
    private FocusSnapshot snapshot;
    private DateTime? nextEvent;
    private ListLogger logger;

    [SetUp]
    public void Setup()
    {
        sent.Clear();
        now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        active = true;
        nextEvent = null;
        snapshot = new FocusSnapshot
        {
            Revision = 1, Status = "ok",
            Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Kat is done", Steps = new List<GuideStep>() }
        };
        api = new Mock<IRecommendationApi>();
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ReturnsAsync(() => snapshot);
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RecommendationPlan { NextEventAt = nextEvent });
        var socket = new Mock<IMinecraftSocket>();
        var claims = new Mock<IMethodClaims>();
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string>());
        socket.Setup(s => s.GetService<IMethodClaims>()).Returns(claims.Object);
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.SetupGet(s => s.SessionInfo).Returns(new SessionInfo { McName = "Ekwav" });
        socket.Setup(s => s.FormatPrice(It.IsAny<double>())).Returns<double>(p => p.ToString("N0"));
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        var service = new RecommendationService(api.Object, NullLogger<RecommendationService>.Instance);
        var slot = new GuideSlot(socket.Object, () => active, null, () => now);
        logger = new ListLogger();
        refresher = new GuideRefresher(socket.Object, slot, () => service, () => active, () => now, logger);
    }

    private async Task<bool> Activity()
    {
        var started = refresher.OnActivity();
        await refresher.Idle;
        return started;
    }

    [Test]
    public async Task ActivityPullsTheFocusAndDrawsIt()
    {
        (await Activity()).Should().BeTrue();

        sent.Should().ContainSingle();
        sent[0].data.Should().Contain("Kat is done");
    }

    [Test]
    public async Task IdleMethodCheckRetriesAfterAFailedRead()
    {
        snapshot.Focus = new Recommendation { Kind = "active_task", Id = "active_task:Wheat", Title = "Farm wheat" };
        await Activity();
        now = now.AddMinutes(5);
        var focus = api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()));
        focus.ThrowsAsync(new TimeoutException());
        refresher.Tick().Should().BeTrue();
        await refresher.Idle;
        refresher.Tick().Should().BeFalse();

        now = now.AddMinutes(1);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "idle", Revision = 2 });
        refresher.Tick().Should().BeTrue();
        await refresher.Idle;
        refresher.LastFocus.Status.Should().Be("idle");
    }

    [Test]
    public async Task APlanOlderThanTheMaxAgeIsNotKnown()
    {
        await Activity();
        var plan = refresher.LastPlan;
        plan.Should().NotBeNull();
        refresher.PlanNoOlderThan(TimeSpan.FromMinutes(10)).Should().BeSameAs(plan);

        now += TimeSpan.FromMinutes(11);

        refresher.PlanNoOlderThan(TimeSpan.FromMinutes(10)).Should().BeNull();
        refresher.LastPlan.Should().BeSameAs(plan);
    }

    [Test]
    public void ARememberedPlanRestartsTheAge()
    {
        refresher.RememberPlan(new RecommendationPlan());
        now += TimeSpan.FromMinutes(11);

        refresher.RememberPlan(new RecommendationPlan());

        refresher.PlanNoOlderThan(TimeSpan.FromMinutes(10)).Should().NotBeNull();
    }

    [Test]
    public void WritesGetALongerTimeoutThanReads()
    {
        RecommendationService.WriteTimeout.Should().BeGreaterThan(RecommendationService.ReadTimeout);
    }

    [Test]
    public async Task ActivityIsDebouncedToOncePerFortyFiveSeconds()
    {
        await Activity();
        now = now.AddSeconds(44);
        (await Activity()).Should().BeFalse();
        now = now.AddSeconds(2);
        (await Activity()).Should().BeTrue();

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task UnchangedRevisionAndContentDoNotRedraw()
    {
        await Activity();
        now = now.AddSeconds(46);
        await Activity();

        sent.Should().ContainSingle();
    }

    [Test]
    public async Task ARestartedRevisionCounterStillRedraws()
    {
        snapshot.Revision = 50;
        await Activity();
        snapshot.Revision = 2;
        snapshot.Focus.Title = "Forge is done";
        now = now.AddSeconds(46);
        await Activity();

        sent.Should().HaveCount(2);
    }

    [Test]
    public async Task InactiveSessionsNeverCallTheService()
    {
        active = false;

        (await Activity()).Should().BeFalse();

        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ThePlansNextEventTriggersARefreshOnThePing()
    {
        nextEvent = now.AddMinutes(3);
        await Activity();
        snapshot.Focus.Title = "Forge is done";

        now = now.AddMinutes(1);
        refresher.Tick().Should().BeFalse();
        now = now.AddMinutes(3);
        refresher.Tick().Should().BeTrue();
        await refresher.Idle;

        sent.Last().data.Should().Contain("Forge is done");
    }

    [Test]
    public async Task TheFocusRefreshAtTriggersARefreshEarlierThanThePlanEvent()
    {
        nextEvent = now.AddMinutes(30);
        snapshot.Focus.RefreshAt = now.AddMinutes(2);
        await Activity();
        snapshot.Revision = 2;
        snapshot.Focus.Title = "Minions are full";

        now = now.AddMinutes(1);
        refresher.Tick().Should().BeFalse();
        now = now.AddMinutes(2);
        refresher.Tick().Should().BeTrue();
        await refresher.Idle;

        sent.Last().data.Should().Contain("Minions are full");
    }

    [Test]
    public async Task APlanEventSurvivesARefreshThatTheFocusRefreshAtTriggered()
    {
        nextEvent = now.AddMinutes(30);
        snapshot.Focus.RefreshAt = now.AddMinutes(2);
        await Activity();
        now = now.AddMinutes(3);
        refresher.Tick().Should().BeTrue();
        await refresher.Idle;

        now = now.AddMinutes(28);

        refresher.Tick().Should().BeTrue("the plan event at 30 minutes is still due");
    }

    [Test]
    public async Task ARefreshAtThatAlreadyPassedDoesNotPullOnEveryPing()
    {
        snapshot.Focus.RefreshAt = now.AddMinutes(-5);
        await Activity();

        now = now.AddMinutes(2);

        refresher.Tick().Should().BeFalse();
    }

    [Test]
    public async Task ARefreshNowIgnoresTheDebounce()
    {
        await Activity();
        snapshot.Revision = 2;
        snapshot.Focus.Title = "Forge is done";

        await refresher.RefreshNow();

        sent.Last().data.Should().Contain("Forge is done");
    }

    [Test]
    public async Task AFailingServiceNeverThrowsOutOfTheBackgroundRefresh()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        var run = async () => await Activity();

        await run.Should().NotThrowAsync();
        sent.Should().BeEmpty();
    }

    [Test]
    public async Task FailuresBackOffExponentiallyAndASuccessResets()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        var waits = new List<TimeSpan>();
        for (var i = 0; i < 4; i++)
        {
            await Activity();
            waits.Add(refresher.FocusBackoff.Current);
            now = now.AddMinutes(10);
        }
        waits.Should().Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(80));

        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        await Activity();

        refresher.FocusBackoff.Current.Should().Be(TimeSpan.Zero);
        sent.Should().ContainSingle();
    }

    [Test]
    public void BackoffIsCappedAtFiveMinutes()
    {
        var backoff = new RefreshBackoff();
        TimeSpan last = default;
        for (var i = 0; i < 12; i++)
            last = backoff.Failed(now);

        last.Should().Be(TimeSpan.FromMinutes(5));
        backoff.IsWaiting(now.AddMinutes(4)).Should().BeTrue();
        backoff.IsWaiting(now.AddMinutes(6)).Should().BeFalse();
    }

    [Test]
    public async Task APlanOutageBacksOffTheLookupWithoutBlockingTheFocus()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Activity();
        refresher.PlanBackoff.Current.Should().Be(TimeSpan.FromSeconds(10));
        now = now.AddMinutes(6);
        await Activity();

        refresher.PlanBackoff.Current.Should().Be(TimeSpan.FromSeconds(20));
        refresher.FocusBackoff.Current.Should().Be(TimeSpan.Zero);
    }

    [Test]
    public async Task ActivityDuringTheBackoffDoesNotCallTheService()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        for (var i = 0; i < 4; i++)
        {
            await Activity();
            now = now.AddMinutes(10);
        }
        now = now.AddSeconds(-540);

        (await Activity()).Should().BeFalse("the 80 s backoff of the fourth failure is not over");
    }

    [Test]
    public async Task ANullSnapshotIsAFailureNotASuccess()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ReturnsAsync((FocusSnapshot)null);

        await Activity();

        refresher.FocusBackoff.Current.Should().Be(TimeSpan.FromSeconds(10));
        sent.Should().BeEmpty();
    }

    [Test]
    public async Task EachFailureLogsOneWarningAndOnlyTheFirstOfAStreakHasTheStackTrace()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Activity();
        now = now.AddMinutes(10);
        await Activity();

        var warnings = logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
        warnings.Should().HaveCount(2);
        warnings[0].Exception.Should().NotBeNull();
        warnings[1].Exception.Should().BeNull();
    }

    [Test]
    public async Task AnEventLearnedByARunTriggeredByTheTickIsNotLost()
    {
        nextEvent = now.AddMinutes(3);
        await Activity();
        now = now.AddMinutes(6);
        nextEvent = now.AddMinutes(4);

        refresher.Tick().Should().BeTrue();
        await refresher.Idle;
        now = now.AddMinutes(5);

        refresher.Tick().Should().BeTrue("the event learned during the run is due");
    }

    private Mock<IRecommendationApi> GateFocus(TaskCompletionSource gate)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .Returns(async (string _, int _, CancellationToken _) =>
            {
                await gate.Task;
                return snapshot;
            });
        return api;
    }

    private void VerifyFocusReads(int count)
        => api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()), Times.Exactly(count));

    [Test]
    public async Task APushRefreshesRightAway_DespiteTheActivityDebounce()
    {
        await Activity();
        snapshot.Revision = 2;
        snapshot.Focus.Title = "Claim the Forge";
        now = now.AddSeconds(1);

        refresher.OnPush(2).Should().BeTrue();
        await refresher.Idle;

        sent.Last().data.Should().Contain("Claim the Forge");
    }

    [Test]
    public async Task APushOfTheRevisionAlreadyShown_IsIgnored()
    {
        await Activity();

        refresher.OnPush(1).Should().BeFalse();

        VerifyFocusReads(1);
    }

    [Test]
    public async Task PushesDuringARunningRefresh_CoalesceIntoOneFollowUp()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GateFocus(gate);
        refresher.OnPush(2).Should().BeTrue();
        var first = refresher.Idle;

        refresher.OnPush(3).Should().BeFalse("a refresh is running");
        refresher.OnPush(4).Should().BeFalse();
        snapshot.Revision = 4;
        gate.SetResult();
        await first;
        await refresher.Idle;

        VerifyFocusReads(2);
        refresher.OnPush(4).Should().BeFalse("the follow-up showed revision 4");
    }

    [Test]
    public async Task APushDuringARefreshNow_IsFollowedUp()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GateFocus(gate);
        var refresh = refresher.RefreshNow();

        refresher.OnPush(2).Should().BeFalse("the refresh after a change is running");
        snapshot.Revision = 2;
        gate.SetResult();
        await refresh;
        await refresher.Idle;

        VerifyFocusReads(2);
    }

    [Test]
    public async Task APushDuringTheBackoff_IsIgnored()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        await Activity();

        refresher.OnPush(5).Should().BeFalse();

        VerifyFocusReads(1);
    }

    [Test]
    public void APushToAnInactiveSession_CallsNothing()
    {
        active = false;

        refresher.OnPush(2).Should().BeFalse();

        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task APendingPlan_IsReadAgainShortly_UntilItIsComplete()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads == 1 ? PendingPlan() : new RecommendationPlan());
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => reads >= 2);
        await refresher.Idle;

        reads.Should().Be(2, "the complete plan ends the refinement");
        VerifyFocusReads(2);
    }

    [Test]
    public async Task APlanThatStaysPending_IsReadAgainOnlyAFewTimes()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { reads++; return PendingPlan(); });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => reads > GuideRefresher.MaxRefinements);
        await Task.Delay(100);
        await refresher.Idle;

        reads.Should().Be(GuideRefresher.MaxRefinements + 1);
    }

    [Test]
    public async Task AnUnavailableFocus_IsReadAgainShortly_AndTheAnswerIsShown()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads == 1 ? new FocusSnapshot { Revision = 1, Status = "unavailable" } : snapshot);
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => sent.Count >= 2);
        await refresher.Idle;

        reads.Should().Be(2);
        sent[0].data.Should().Contain("Working out your next step");
        sent[1].data.Should().Contain("Kat is done");
    }

    [Test]
    public async Task AnUnavailableFocusFromRefreshNow_IsReadAgainToo()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { reads++; return snapshot; });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await refresher.RefreshNow(new FocusSnapshot { Revision = 1, Status = "unavailable" });
        await WaitFor(() => reads >= 1);
        await refresher.Idle;

        sent.Should().Contain(r => r.data.Contains("Kat is done"));
    }

    [Test]
    public async Task AnUnavailableFocusThatStays_IsReadAgainOnlyAFewTimes()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FocusSnapshot { Revision = ++reads, Status = "unavailable" });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => reads > GuideRefresher.MaxRefinements);
        await Task.Delay(100);
        await refresher.Idle;

        reads.Should().Be(GuideRefresher.MaxRefinements + 1);
    }

    [Test]
    public async Task AnUnavailableFocusThatStays_ShowsANeutralLineInsteadOfWorking()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FocusSnapshot { Revision = ++reads, Status = "unavailable" });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => reads > GuideRefresher.MaxRefinements);
        await Task.Delay(100);
        await refresher.Idle;

        sent.First().data.Should().Contain("Working out your next step");
        sent.Last().data.Should().Contain("No advice right now").And.NotContain("Working out");
    }

    [Test]
    public async Task TheUnavailableRetries_StartOverAfterAnAppliedSnapshot()
    {
        var reads = 0;
        var unavailable = true;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => unavailable
                ? new FocusSnapshot { Revision = 100 + ++reads, Status = "unavailable" }
                : new FocusSnapshot { Revision = 1000 + ++reads, Status = "idle" });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);
        await Activity();
        await WaitFor(() => reads > GuideRefresher.MaxRefinements);
        await Quiet();
        var exhaustedReads = reads;

        unavailable = false;
        await refresher.RefreshNow();
        await Quiet();
        unavailable = true;
        await refresher.RefreshNow();
        await Quiet();
        await WaitFor(() => reads >= exhaustedReads + 1 + GuideRefresher.MaxRefinements + 1);
        await Quiet();

        reads.Should().Be(exhaustedReads + 1 + GuideRefresher.MaxRefinements + 1);
    }

    [Test]
    public async Task APendingPlanTogetherWithAnUnavailableFocus_DoesNotHalveTheFocusRetries()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FocusSnapshot { Revision = ++reads, Status = "unavailable" });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => PendingPlan());
        refresher.RefineDelay = TimeSpan.FromMilliseconds(1);

        await Activity();
        await WaitFor(() => reads > GuideRefresher.MaxRefinements);
        await Quiet();

        reads.Should().BeGreaterThan(GuideRefresher.MaxRefinements, "the plan refinements do not spend the focus budget");
        sent.Last().data.Should().Contain("No advice right now");
    }

    [Test]
    public async Task Stopping_EndsAWaitingRefinement()
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { Interlocked.Increment(ref reads); return PendingPlan(); });
        refresher.RefineDelay = TimeSpan.FromMilliseconds(200);

        await Activity();
        refresher.Stop();
        await Task.Delay(400);

        reads.Should().Be(1);
        refresher.Stopping.IsCancellationRequested.Should().BeTrue();
    }

    [Test]
    public async Task APushThatCannotStart_WhileTheRunnerChecksForAFollowUp_IsStillFetched()
    {
        // regression: the push marked its follow-up only after failing to start; a runner that released and
        // checked in between found nothing, and the push was lost
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GateFocus(gate);
        using var runnerChecked = new ManualResetEventSlim();
        var pusherWaiting = 0;
        refresher.TestProbe = point =>
        {
            if (point == "followup-checked")
                runnerChecked.Set();
            if (point == "start-failed" && Interlocked.Exchange(ref pusherWaiting, 1) == 0)
                runnerChecked.Wait(TimeSpan.FromSeconds(5));
        };
        refresher.OnPush(2).Should().BeTrue();
        var first = refresher.Idle;

        var push = Task.Run(() => refresher.OnPush(3));
        await WaitFor(() => Volatile.Read(ref pusherWaiting) == 1);
        gate.SetResult();
        await first;
        await push;
        await Quiet();

        VerifyFocusReads(2);
    }

    /// <summary>Waits until no refresh runs and none was started by a follow-up.</summary>
    private async Task Quiet()
    {
        while (true)
        {
            var idle = refresher.Idle;
            await idle;
            await Task.Delay(2);
            if (refresher.Idle == idle)
                return;
        }
    }

    private static RecommendationPlan PendingPlan() => new()
    {
        ProviderStatus = new List<RecommendationProviderStatus> { new() { Provider = "active_task", State = GuideRefresher.PendingState } }
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(5);
        condition().Should().BeTrue();
    }

    [Test]
    public async Task TheFocusIsDrawnWhileTheSlowPlanIsStillLoading()
    {
        var planGate = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).Returns(planGate.Task);

        refresher.OnActivity().Should().BeTrue();
        await WaitUntil(() => sent.Count == 1);

        sent[0].data.Should().Contain("Kat is done");
        refresher.Idle.IsCompleted.Should().BeFalse("the single flight lasts until the plan read ended");
        planGate.SetResult(new RecommendationPlan());
        await refresher.Idle;
        sent.Should().ContainSingle();
    }

    [Test]
    public async Task AFocusPushIsAppliedWhileThePlanReadIsStillInFlight()
    {
        var planGate = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).Returns(planGate.Task);
        refresher.OnActivity();
        await WaitUntil(() => sent.Count == 1);
        snapshot = new FocusSnapshot { Revision = 2, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:x", Title = "Forge is done", Steps = new List<GuideStep>() } };

        refresher.OnPush(2); // started right away, or a follow-up when it races the release
        await WaitUntil(() => sent.Count == 2);

        planGate.Task.IsCompleted.Should().BeFalse("the push did not wait for the plan read");
        sent.Last().data.Should().Contain("Forge is done");
        planGate.SetResult(new RecommendationPlan());
        await Quiet();
        sent.Should().HaveCount(2);
        sent.Last().data.Should().Contain("Forge is done", "the plan result never overwrites the newer focus");
    }

    [Test]
    public async Task ThePlanReadsOnlyOncePerIntervalEvenWhenPushesRefreshTheFocus()
    {
        var planGate = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).Returns(planGate.Task);
        refresher.OnActivity();
        await WaitUntil(() => sent.Count == 1);
        snapshot = new FocusSnapshot { Revision = 2, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:x", Title = "Forge is done", Steps = new List<GuideStep>() } };
        refresher.OnPush(2); // started right away, or a follow-up when it races the release
        await WaitUntil(() => sent.Count == 2);

        planGate.SetResult(new RecommendationPlan());
        await Quiet();

        api.Verify(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task TheLastPlanAndFocusAreKeptForQuickAnswers()
    {
        await Activity();

        refresher.LastFocus.Should().BeSameAs(snapshot);
        refresher.LastPlan.Should().NotBeNull();
    }

    [Test]
    public async Task APlanFailureStillShowsTheFocus()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        await Activity();

        sent.Should().ContainSingle();
        refresher.PlanBackoff.Failures.Should().Be(1);
    }

    [Test]
    public async Task AFocusFailureStillWaitsForThePlanBeforeReleasing()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        await Activity();

        refresher.FocusBackoff.Failures.Should().Be(1);
        api.Verify(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task TheFirstActivityAfterConnectRefreshesWithoutWaitingForTheDebounce()
    {
        (await Activity()).Should().BeTrue();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }
}
