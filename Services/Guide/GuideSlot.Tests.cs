using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared.Goals;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class GuideSlotTests
{
    private readonly List<Response> sent = new();
    private DateTime now;
    private bool enabled;
    private FakeStore store;
    private GuideSlot slot;

    private class FakeStore : IGuideSourceStore
    {
        public GuideSource? Saved;
        public GuideSource? Remembered;
        public TaskCompletionSource<GuideSource?> Pending;
        public int Saves;
        public Task<GuideSource?> Load() => Pending?.Task ?? Task.FromResult(Remembered);
        public Task Save(GuideSource source)
        {
            Saved = source;
            Saves++;
            return Task.CompletedTask;
        }
    }

    [SetUp]
    public void Setup()
    {
        sent.Clear();
        now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        enabled = true;
        store = new FakeStore { Remembered = GuideSource.Advisor };
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        slot = new GuideSlot(socket.Object, () => enabled, store, () => now);
        slot.EnsureSourceLoaded().Wait();
    }

    private static JObject Goals(string title = "Craft Hyperion", int done = 0)
        => JObject.Parse($$"""{"id":3,"title":null,"lines":[{"text":"§6§lGoal: §f{{title}} §7{{done}}/5 steps","hover":null,"onClick":"/cofl goal cancel {{title}}"}],"ttl":600,"clear":false}""");

    private const string Header = "§6§lGoal: §fCraft Hyperion §70/5 steps";

    /// <summary>Focused goal <paramref name="focus"/> with the other goals as click-to-focus lines.</summary>
    private static JObject GoalList(string focus, bool complete = false, params string[] others)
    {
        var lines = new JArray(JObject.Parse($$"""{"text":"§6§lGoal: §f{{focus}} §71/5 steps","onClick":"/cofl goal cancel {{focus}}"}"""));
        if (complete)
            lines.Add(JObject.Parse("""{"text":"§aGoal complete, all steps are done","onClick":null}"""));
        foreach (var other in others)
            lines.Add(JObject.Parse($$"""{"text":"§7▸ {{other}} 0/5","onClick":"/cofl goal focus {{other}}"}"""));
        return new JObject { ["id"] = 3, ["lines"] = lines, ["ttl"] = 600, ["clear"] = false };
    }

    private static JObject NoGoals() => JObject.Parse("""{"id":3,"title":null,"lines":[],"ttl":600,"clear":true}""");

    private static InfoDisplayDto Advisor(string text = "Composter is full")
        => new() { Title = "§6§lAdvisor", Lines = { new ChatPartDto { Text = text } } };

    private JObject Last => JObject.Parse(sent.Last().data);
    private IEnumerable<string> LastLines => ((JArray)Last["lines"]).Select(l => (string)l["text"]);

    [Test]
    public async Task AProgressUpdateOfTheSameGoalKeepsTheAdvisor()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(Goals());
        var before = sent.Count;

        slot.OnGoalDisplay(Goals(done: 2));

        slot.Source.Should().Be(GuideSource.Advisor);
        sent.Count.Should().Be(before, "the goal display is held back while the advisor is chosen");
        LastLines.Should().Equal("Composter is full");
        slot.HasGoals.Should().BeTrue();
        await Task.Yield();
        store.Saves.Should().Be(0);
    }

    [Test]
    public void ACreatedGoalSwitchesTheSlotToTheGoals()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");

        slot.ExpectGoal();
        slot.OnGoalDisplay(Goals());

        slot.Source.Should().Be(GuideSource.Goals);
        LastLines.First().Should().Be(Header);
        store.Saved.Should().Be(GuideSource.Goals);
    }

    [Test]
    public void AGoalThatArrivesWithoutBeingCreatedDoesNotSwitch()
    {
        slot.SetAdvisor(Advisor(), "x");

        slot.OnGoalDisplay(Goals());

        slot.Source.Should().Be(GuideSource.Advisor);
        LastLines.Should().Equal("Composter is full");
    }

    [Test]
    public void TheNextGoalGettingFocusDoesNotSwitchAnAdvisorUser()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(GoalList("A", false, "B"));

        slot.OnGoalDisplay(GoalList("B"));

        slot.Source.Should().Be(GuideSource.Advisor);
        LastLines.Should().Equal("Composter is full");
    }

    [Test]
    public void AnExpectedGoalWaitsForTheNewGoalNotForAProgressUpdate()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(GoalList("A"));
        slot.ExpectGoal();

        slot.OnGoalDisplay(GoalList("A", false));
        slot.Source.Should().Be(GuideSource.Advisor);
        slot.OnGoalDisplay(GoalList("B", false, "A"));

        slot.Source.Should().Be(GuideSource.Goals);
    }

    [Test]
    public async Task ALoginWithAStoredAdvisorStaysOnTheAdvisorWithoutFlicker()
    {
        var gate = new FakeStore { Pending = new TaskCompletionSource<GuideSource?>() };
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        var login = new GuideSlot(socket.Object, () => true, gate, () => now);
        sent.Clear();

        login.OnGoalDisplay(Goals());
        login.OnGoalDisplay(NoGoals());
        login.OnGoalDisplay(Goals());
        sent.Should().BeEmpty("nothing is decided before the source is loaded");
        login.SetAdvisor(Advisor(), "x");
        gate.Pending.SetResult(GuideSource.Advisor);
        await login.EnsureSourceLoaded();

        login.Source.Should().Be(GuideSource.Advisor);
        sent.Select(r => JObject.Parse(r.data)).Should().OnlyContain(d => d["clear"].Value<bool>() == false);
        JObject.Parse(sent.Last().data)["lines"].First["text"].ToString().Should().Be("Composter is full");
    }

    [Test]
    public async Task WithNothingStoredAGoalUserKeepsSeeingTheGoals()
    {
        var fresh = new FakeStore { Remembered = null };
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        var login = new GuideSlot(socket.Object, () => true, fresh, () => now);
        await login.EnsureSourceLoaded();
        sent.Clear();

        login.OnGoalDisplay(Goals());

        login.Source.Should().Be(GuideSource.Goals);
        LastLines.First().Should().Be(Header);
    }

    [Test]
    public async Task AWalkGoalEndingWhileOtherGoalsRemainReturnsToTheAdvisor()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(GoalList("A"));
        slot.ExpectGoal(returnWhenDone: true);
        slot.OnGoalDisplay(GoalList("W", false, "A"));
        slot.Source.Should().Be(GuideSource.Goals);

        slot.OnGoalDisplay(GoalList("W", false, "A"));
        slot.Source.Should().Be(GuideSource.Goals, "still running");
        slot.OnGoalDisplay(GoalList("A"));

        slot.Source.Should().Be(GuideSource.Advisor);
        LastLines.Should().Equal("Composter is full");
        await Task.Yield();
        store.Saved.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public void ACompleteWalkGoalReturnsToTheAdvisorEvenBeforeItIsRemoved()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.ExpectGoal(returnWhenDone: true);
        slot.OnGoalDisplay(GoalList("W", false, "A"));

        slot.OnGoalDisplay(GoalList("W", true, "A"));

        slot.Source.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public async Task AGoalFromAGoalCommandDoesNotReturnWhenItsFocusMoves()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.ExpectGoal();
        slot.OnGoalDisplay(GoalList("W", false, "A"));

        slot.OnGoalDisplay(GoalList("A", false, "W"));

        slot.Source.Should().Be(GuideSource.Goals);
        await Task.Yield();
    }

    [Test]
    public async Task AdvisorUpdatesDoNotOverwriteTheChosenGoalView()
    {
        slot.OnGoalDisplay(Goals());
        await slot.ShowGoals();

        slot.SetAdvisor(Advisor("Forge is ready"), "Forge is ready");

        sent.Select(r => JObject.Parse(r.data)["lines"].First["text"].ToString()).Should().OnlyContain(t => t == Header);
        LastLines.Should().Equal(Header, "§7▸ Advisor: §fForge is ready");
    }

    [Test]
    public async Task SwitchingWorksInBothDirectionsAndIsRemembered()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(Goals());

        (await slot.ShowGoals()).Should().BeTrue();
        LastLines.Should().Equal(Header, "§7▸ Advisor: §fComposter is full");
        ((JArray)Last["lines"]).Last["onClick"].ToString().Should().Be("/cofl op advisor");
        store.Saved.Should().Be(GuideSource.Goals);

        await slot.ShowAdvisor();
        LastLines.Should().Equal("Composter is full");
        store.Saved.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public async Task ShowingGoalsWithoutGoalsIsRefused()
    {
        slot.SetAdvisor(Advisor(), "x");

        (await slot.ShowGoals()).Should().BeFalse();
        slot.Source.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public async Task ACompletedGoalReturnsTheSlotToTheAdvisor()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(Goals());
        await slot.ShowGoals();

        slot.OnGoalDisplay(NoGoals());

        slot.Source.Should().Be(GuideSource.Advisor);
        LastLines.Should().Equal("Composter is full");
        store.Saved.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public async Task HandOffSwitchesToTheGoalOnceItArrives()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(NoGoals());

        slot.ExpectGoal(returnWhenDone: true);
        slot.OnGoalDisplay(NoGoals());
        slot.Source.Should().Be(GuideSource.Advisor, "the stale clear must not end the wait");
        slot.OnGoalDisplay(Goals("Walk: composter"));

        slot.Source.Should().Be(GuideSource.Goals);
        LastLines.First().Should().Contain("Walk: composter");
        await Task.Yield();
        store.Saved.Should().Be(GuideSource.Goals);
    }

    [Test]
    public void HandOffWaitExpires()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(Goals());
        slot.ExpectGoal();
        now = now.AddMinutes(2);

        slot.OnGoalDisplay(Goals("Other"));

        slot.Source.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public void ResendsBeforeTheLifetimeLapses()
    {
        slot.SetAdvisor(Advisor(), "x");
        sent.Should().ContainSingle();

        now = now.AddSeconds(300);
        slot.Tick().Should().BeFalse();
        now = now.AddSeconds(130);
        slot.Tick().Should().BeTrue();

        sent.Should().HaveCount(2);
        sent[1].data.Should().Be(sent[0].data);
        GuideSlot.ResendAfter.TotalSeconds.Should().BeLessThan(600);
    }

    [Test]
    public void TickClearsWhenTheAdvisorIsNoLongerEnabled()
    {
        slot.SetAdvisor(Advisor(), "x");

        enabled = false;
        slot.Tick().Should().BeTrue();

        Last["clear"].Value<bool>().Should().BeTrue();
        slot.Tick().Should().BeFalse("nothing is shown any more");
    }

    [Test]
    public void TickShowsTheAdvisorOnceItBecomesEnabled()
    {
        enabled = false;
        slot.SetAdvisor(Advisor(), "x");
        sent.Should().BeEmpty();

        enabled = true;
        slot.Tick().Should().BeTrue();

        LastLines.Should().Equal("Composter is full");
        slot.Tick().Should().BeFalse("unchanged and not yet due for a re-send");
    }

    [Test]
    public void IdenticalContentIsNotSentTwiceWithinTheLifetime()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.SetAdvisor(Advisor(), "x");

        sent.Should().ContainSingle();
    }

    [Test]
    public void WithoutTheAdvisorTheGoalDisplayPassesThroughExactlyAsBefore()
    {
        enabled = false;

        slot.OnGoalDisplay(Goals());
        slot.OnGoalDisplay(Goals());
        slot.OnGoalDisplay(Goals());

        sent.Should().HaveCount(3, "SkyApi's re-push must reach the mod every time");
        sent.Select(r => r.data).Distinct().Should().ContainSingle();
        LastLines.Should().Equal(Header);
        now = now.AddMinutes(30);
        slot.Tick().Should().BeFalse("an AFK display lapses on its own");
        sent.Should().HaveCount(3);
        slot.OnGoalDisplay(NoGoals());
        Last["clear"].Value<bool>().Should().BeTrue();
    }

    [Test]
    public async Task SessionsWithoutTheFeatureCauseNoSettingsWrites()
    {
        enabled = false;
        slot.ExpectGoal();

        slot.OnGoalDisplay(Goals());
        slot.OnGoalDisplay(NoGoals());
        await Task.Yield();

        store.Saves.Should().Be(0);
        slot.Source.Should().Be(GuideSource.Advisor, "the stored value is untouched");
    }

    [Test]
    public void HidingTheAdvisorFallsBackToTheGoals()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(Goals());

        enabled = false;
        slot.Refresh();

        LastLines.Should().Equal(Header);
    }

    [Test]
    public void NothingIsSentToModsWithoutInfoDisplays()
    {
        var old = new Mock<IMinecraftSocket>();
        old.SetupGet(s => s.Version).Returns("1.5.0");
        old.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        var oldSlot = new GuideSlot(old.Object, () => true, store, () => now);

        oldSlot.SetAdvisor(Advisor(), "x");
        oldSlot.OnGoalDisplay(Goals());

        sent.Should().BeEmpty();
    }

    [Test]
    public void AGoalAddRunByAWalkKeepsTheReturnToTheAdvisor()
    {
        slot.SetAdvisor(Advisor(), "Composter is full");
        slot.OnGoalDisplay(GoalList("A"));
        slot.ExpectGoal(returnWhenDone: true);
        slot.ExpectGoal(); // what /cofl goal add does once the walk executes it
        slot.OnGoalDisplay(GoalList("W", false, "A"));
        slot.Source.Should().Be(GuideSource.Goals);

        slot.OnGoalDisplay(GoalList("A"));

        slot.Source.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public void AGoalAddSwitchesEvenWhenTheFocusStaysOnTheOldGoal()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(GoalList("A"));
        slot.ExpectGoal();

        slot.OnGoalDisplay(GoalList("A", false, "W"));

        slot.Source.Should().Be(GuideSource.Goals);
        LastLines.First().Should().Contain("Goal: §fA");
    }

    [Test]
    public void ProgressOfTheOldGoalWhileWaitingDoesNotSwitch()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(GoalList("A", false, "B"));
        slot.ExpectGoal();

        slot.OnGoalDisplay(GoalList("A", false, "B"));

        slot.Source.Should().Be(GuideSource.Advisor);
    }

    [Test]
    public void TheAdvisorContentExpiresDuringAnOutage()
    {
        slot.SetAdvisor(Advisor(), "x");
        now = now.AddMinutes(16);

        slot.Tick().Should().BeTrue();

        Last["clear"].Value<bool>().Should().BeTrue();
    }

    [Test]
    public void AnExpiredAdvisorFallsBackToTheGoalDisplay()
    {
        slot.SetAdvisor(Advisor(), "x");
        slot.OnGoalDisplay(Goals());
        now = now.AddMinutes(16);

        slot.Tick().Should().BeTrue();

        LastLines.Should().Equal(Header);
    }

    [Test]
    public void ConfirmingTheSnapshotKeepsTheAdvisorAlive()
    {
        slot.SetAdvisor(Advisor(), "x");
        now = now.AddMinutes(14);
        slot.ConfirmAdvisorFresh();
        now = now.AddMinutes(14);

        slot.Tick().Should().BeTrue("only the periodic re-send, the content is still current");

        LastLines.Should().Equal("Composter is full");
    }

    [Test]
    public async Task AClearThatArrivesWhileLoadingIsAppliedOnceLoaded()
    {
        var pending = new FakeStore { Pending = new TaskCompletionSource<GuideSource?>() };
        var login = new GuideSlot(SocketMock().Object, () => true, pending, () => now);
        login.OnGoalDisplay(NoGoals());
        sent.Should().BeEmpty();

        pending.Pending.SetResult(GuideSource.Advisor);
        await login.EnsureSourceLoaded();

        sent.Should().ContainSingle().Which.data.Should().Contain("\"clear\":true");
    }

    [Test]
    public async Task ASlowStoreFallsBackToTheDefaultAfterTheTimeout()
    {
        var hanging = new FakeStore { Pending = new TaskCompletionSource<GuideSource?>() };
        var login = new GuideSlot(SocketMock().Object, () => true, hanging, () => now, loadTimeout: TimeSpan.FromMilliseconds(50));
        login.OnGoalDisplay(Goals());
        sent.Should().BeEmpty();

        await login.EnsureSourceLoaded();

        login.Source.Should().Be(GuideSource.Goals);
        LastLines.First().Should().Be(Header);
    }

    private Mock<IMinecraftSocket> SocketMock()
    {
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        return socket;
    }

    [Test]
    public async Task OptingOutWhileAGoalDisplayArrivesPersistsAndLoadsNothing()
    {
        var calls = 0;
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(s => s.Version).Returns("2.0.0");
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        // enabled while the display is handled, opted out by the time it would be saved
        var racing = new GuideSlot(socket.Object, () => ++calls == 1, store, () => now);
        racing.EnsureSourceLoaded().Wait();
        racing.ExpectGoal();

        racing.OnGoalDisplay(Goals());
        await Task.Yield();

        store.Saves.Should().Be(0);
    }

    private GuideSlot NewSlot(IGuideSourceStore source)
    {
        var socket = new Mock<IMinecraftSocket>();
        socket.SetupGet(x => x.Version).Returns("2.0.0");
        return new GuideSlot(socket.Object, () => enabled, source, () => now);
    }

    [Test]
    public void IsShowingAdvisor_DefaultSourceWithoutGoalDisplay_IsTrue()
    {
        var fresh = NewSlot(null);
        fresh.SetAdvisor(Advisor(), "x");

        fresh.Source.Should().Be(GuideSource.Goals);
        fresh.IsShowingAdvisor.Should().BeTrue("ChoosePayload shows the advisor when there are no goals");
    }

    [Test]
    public void IsShowingAdvisor_GoalsSourceWithGoalDisplay_IsFalse()
    {
        var fresh = NewSlot(null);
        fresh.OnGoalDisplay(Goals());
        fresh.SetAdvisor(Advisor(), "x");

        fresh.IsShowingAdvisor.Should().BeFalse();
    }

    [Test]
    public void IsShowingAdvisor_ExpiredAdvisor_IsFalse()
    {
        var fresh = NewSlot(null);
        fresh.SetAdvisor(Advisor(), "x");
        now += GuideSlot.AdvisorMaxAge + TimeSpan.FromSeconds(1);

        fresh.IsShowingAdvisor.Should().BeFalse();
    }

    [Test]
    public void IsShowingAdvisor_SourceNotLoadedYet_IsFalse()
    {
        var pending = new FakeStore { Pending = new TaskCompletionSource<GuideSource?>() };
        var fresh = NewSlot(pending);
        _ = fresh.EnsureSourceLoaded();
        fresh.SetAdvisor(Advisor(), "x");

        fresh.IsShowingAdvisor.Should().BeFalse();
    }

    [Test]
    public void IsShowingAdvisor_AdvisorSourceWithGoalDisplay_IsTrue()
    {
        slot.OnGoalDisplay(Goals());
        slot.SetAdvisor(Advisor(), "x");

        slot.Source.Should().Be(GuideSource.Advisor);
        slot.IsShowingAdvisor.Should().BeTrue();
    }

    [Test]
    public void IsShowingAdvisor_Disabled_IsFalse()
    {
        slot.SetAdvisor(Advisor(), "x");
        enabled = false;

        slot.IsShowingAdvisor.Should().BeFalse();
    }
}
