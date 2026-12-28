using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.PlayerState.Client.Model;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Newtonsoft.Json;

namespace Coflnet.Sky.ModCommands.Services;

public class GuideDisplayRendererTests
{
    private static string Format(double value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private static Recommendation Composter(double? min = 1, double? max = 2, double? profit = 410_000)
        => new()
        {
            Kind = "composter",
            Id = "composter:collect",
            Type = "collect",
            Title = "Composter is full",
            Summary = "Collect and refill the composter",
            Value = new ValueEstimate { OneOffProfit = profit, ActiveMinutesMin = min, ActiveMinutesMax = max },
            Steps = new List<GuideStep>
            {
                new() { Text = "Warp to the garden", OnClick = "/warp garden", Status = "todo" },
                new() { Text = "Open the composter", Status = "todo" }
            }
        };

    private static Recommendation Next(string title = "Forge is ready")
        => new()
        {
            Kind = "forge", Id = "forge:collect", Title = title,
            Value = new ValueEstimate { OneOffProfit = 90_000, ActiveMinutesMin = 1, ActiveMinutesMax = 2 }
        };

    private static FocusSnapshot Snapshot(Recommendation focus, bool pinned = false, params Recommendation[] queue)
        => new() { Revision = 4, Focus = focus, Pinned = pinned, Status = "ok", Queue = queue.ToList() };

    private static InfoDisplayDto Render(FocusSnapshot snapshot) => GuideDisplayRenderer.Render(snapshot, Format);

    [Test]
    public void TitleLineShowsValueAndRange()
    {
        var title = Render(Snapshot(Composter())).Lines[0];

        title.Text.Should().Be("§6§lComposter is full §a+410,000 §8· §b1–2 min");
        title.OnClick.Should().Be("/cofl op");
        title.Hover.Should().Contain("Collect and refill the composter").And.Contain("Takes about 1–2 minutes of your time, travel included");
    }

    private static Recommendation Kat(double? profit = 4_200_000, double? perHour = 90_000)
        => new()
        {
            Kind = "kat", Id = "kat:start", Type = "slot", Title = "Start a Kat pet upgrade",
            Value = new ValueEstimate { OneOffProfit = profit, CoinsPerHour = perHour, RateBasis = "wall_hour", ActiveMinutesMin = 2, ActiveMinutesMax = 3, ActiveMinutes = 2.5 }
        };

    [Test]
    public void PassiveTitleShowsProfitForTheAttentionItCosts_NotAPerHourRate()
    {
        var title = Render(Snapshot(Kat())).Lines[0];

        title.Text.Should().Be("§6§lStart a Kat pet upgrade §a+4,200,000 §7for 2–3 min §7· passive");
        title.Text.Should().NotContain("/h");
        title.Hover.Should().Contain("Passive");
    }

    [Test]
    public void PassiveNextTaskLineUsesTheSameForm()
    {
        var line = Render(Snapshot(Composter(), false, Kat())).Lines.Single(l => l.Text.StartsWith("§7Next task"));

        line.Text.Should().Be("§7Next task: §fStart a Kat pet upgrade §a+4,200,000 §7for 2–3 min §7· passive");
    }

    [Test]
    public void PassiveWithoutCycleProfit_FallsBackToTheRateMarkedPassive()
    {
        var title = Render(Snapshot(Kat(profit: null))).Lines[0];

        title.Text.Should().Be("§6§lStart a Kat pet upgrade §a+90,000/h §7· passive");
    }

    [Test]
    public void ActiveTaskKeepsThePerHourRate()
    {
        var active = new Recommendation
        {
            Kind = "active_task", Id = "active_task:Mithril", Title = "Mine Mithril",
            Value = new ValueEstimate { CoinsPerHour = 2_000_000, RateBasis = "active_hour" }
        };

        Render(Snapshot(active)).Lines[0].Text.Should().Be("§6§lMine Mithril §a+2,000,000/h");
    }

    [Test]
    public void PassiveDetailLines_ShowCycleProfit_Minutes_HourlyEquivalent_AndParallelism()
    {
        var lines = GuideDisplayRenderer.PassiveDetailLines(Kat(profit: 210_000_000), Format);

        lines.Should().Equal(
            "§7Profit per cycle: §a+210,000,000",
            "§7Your time: §b2–3 min§7 for starting and collecting, travel included",
            "§7≈ §a5,040,000,000 §7per hour of your time",
            "§7Runs in parallel with your other tasks while Kat works");
    }

    private static Recommendation KatAlone(double? aloneMinutes)
    {
        var kat = Kat();
        kat.Value.RunsAloneMinutes = aloneMinutes;
        return kat;
    }

    [TestCase(1708.0, "1d 4h")]
    [TestCase(300.0, "5h")]
    [TestCase(40.0, "40m")]
    public void PassiveTitle_AppendsHowLongItRunsAlone(double minutes, string expected)
    {
        var title = Render(Snapshot(KatAlone(minutes))).Lines[0];

        title.Text.Should().Be($"§6§lStart a Kat pet upgrade §a+4,200,000 §7for 2–3 min §7· passive, then {expected} alone");
    }

    [TestCase(null)]
    [TestCase(0.0)]
    public void PassiveTitle_OmitsRunsAloneWhenMissingOrNotPositive(double? minutes)
    {
        var title = Render(Snapshot(KatAlone(minutes))).Lines[0];

        title.Text.Should().Be("§6§lStart a Kat pet upgrade §a+4,200,000 §7for 2–3 min §7· passive");
    }

    [Test]
    public void PassiveNextTaskLine_AppendsRunsAlone()
    {
        var line = Render(Snapshot(Composter(), false, KatAlone(1708))).Lines.Single(l => l.Text.StartsWith("§7Next task"));

        line.Text.Should().EndWith("§7· passive, then 1d 4h alone");
    }

    [Test]
    public void PassiveDetailLines_WithRunsAlone_ReplaceTheParallelSentence()
    {
        var lines = GuideDisplayRenderer.PassiveDetailLines(KatAlone(1708), Format);

        lines.Last().Should().Be("§7Then runs on its own for §b1d 4h§7 while you do other tasks");
        lines.Should().NotContain(l => l.Contains("in parallel"));
    }

    [Test]
    public void PassiveDetailLines_AreEmptyForActiveOrUnvaluedItems()
    {
        GuideDisplayRenderer.PassiveDetailLines(Composter(), Format).Should().BeEmpty();
        GuideDisplayRenderer.PassiveDetailLines(Kat(profit: null), Format).Should().BeEmpty();
    }

    [Test]
    public void EqualMinAndMaxShowOneNumber()
    {
        var title = Render(Snapshot(Composter(3, 3))).Lines[0];

        title.Text.Should().EndWith("§8· §b3 min");
        title.Hover.Should().Contain("Takes about 3 minutes");
    }

    [Test]
    public void ActiveTasksWithoutRangeShowNoRange()
    {
        var task = Composter(null, null);
        task.Type = "active_task";

        Render(Snapshot(task)).Lines[0].Text.Should().Be("§6§lComposter is full §a+410,000");
    }

    [Test]
    public void UnknownValueIsLeftOutInsteadOfZero([Values(null, 0d)] double? profit)
    {
        var title = Render(Snapshot(Composter(profit: profit))).Lines[0];

        title.Text.Should().Be("§6§lComposter is full §8· §b1–2 min");
    }

    [Test]
    public void ShowActiveUpfrontCostAndPassiveInvestmentPayback()
    {
        var task = new Recommendation { Type = "active_task", Value = new() { CoinsPerHour = 2000, UpfrontCost = 5000 } };
        GuideDisplayRenderer.ValueSegment(task, Format).Should().Contain("+2,000/h").And.Contain("~5,000 upfront");
        task.Affordable = false;
        Render(Snapshot(task)).Lines[0].Text.Should().Contain("not affordable yet");
        var minion = new Recommendation { Kind = "minion_setup", Type = "investment", Value = new() { RateBasis = "wall_hour", CoinsPerHour = 1000, PaybackHours = 72 } };
        GuideDisplayRenderer.ValueSegment(minion, Format).Should().Contain("+1,000/h").And.Contain("passive").And.Contain("payback 3d");
        minion.Value.Confidence = "low";
        GuideDisplayRenderer.ValueSegment(minion, Format).Should().Contain("payback at least 3d");
    }

    [Test]
    public void UnlockPaybackIsShownInHoursOfPlay()
    {
        var unlock = new Recommendation
        {
            Type = "investment", Title = "Unlock Pests",
            Value = new ValueEstimate { PaybackHours = 72, RateBasis = "active_hour" }
        };
        Render(Snapshot(unlock)).Lines[0].Text.Should().Contain("payback 72h of play");
    }

    [Test]
    public void CoinsPerHourAndPaybackAreFormatted()
    {
        var hourly = Composter();
        hourly.Value = new ValueEstimate { CoinsPerHour = 2_000_000 };
        var investment = Composter();
        investment.Type = "investment";
        investment.Value = new ValueEstimate { PaybackHours = 12.5, OneOffProfit = 5 };

        Render(Snapshot(hourly)).Lines[0].Text.Should().Contain("§a+2,000,000/h");
        Render(Snapshot(investment)).Lines[0].Text.Should().Contain("§apayback 12.5h");
    }

    [Test]
    public void PinnedFocusIsMarked()
    {
        Render(Snapshot(Composter(), pinned: true)).Lines[0].Text.Should().EndWith(" §7(pinned)");
    }

    [Test]
    public void NowLineClickRunsTheStepCommand()
    {
        var now = Render(Snapshot(Composter())).Lines[1];

        now.Text.Should().Be("§eNow: §fWarp to the garden");
        now.OnClick.Should().Be("/warp garden");
    }

    [Test]
    public void NowLineSkipsDoneStepsAndShowsProgress()
    {
        var focus = Composter();
        focus.Steps[0].Status = "done";
        focus.Steps[1].Done = 18;
        focus.Steps[1].Total = 22;

        var now = Render(Snapshot(focus)).Lines[1];

        now.Text.Should().Be("§eNow: §fOpen the composter §7(18/22)");
        now.OnClick.Should().BeNull();
        now.Hover.Should().Be("Moves on by itself once the game shows it is done");
    }

    [Test]
    public void ScanWithoutKnownTotal_ShowsHowManyWereOpened()
    {
        var focus = Composter();
        focus.Type = "scan";
        focus.Steps[0].Status = "done";
        focus.Steps[1].Done = 7;

        Render(Snapshot(focus)).Lines[1].Text.Should().Be("§eNow: §fOpen the composter §7(7 opened)");
    }

    [Test]
    public void ScanWithNothingOpenedYet_ShowsNoCount()
    {
        var focus = Composter();
        focus.Type = "scan";
        focus.Steps[0].Status = "done";
        focus.Steps[1].Done = 0;

        Render(Snapshot(focus)).Lines[1].Text.Should().Be("§eNow: §fOpen the composter");
    }

    [Test]
    public void NonScanStepWithoutTotal_ShowsNoCount()
    {
        var focus = Composter();
        focus.Steps[0].Status = "done";
        focus.Steps[1].Done = 7;

        Render(Snapshot(focus)).Lines[1].Text.Should().Be("§eNow: §fOpen the composter");
    }

    [Test]
    public void ActiveTaskShowsItsLiveStatusAsNow()
    {
        var focus = Composter(null, null);
        focus.Type = "active_task";
        focus.LiveStatus = "1.2M coins/h over the last 10 min";

        Render(Snapshot(focus)).Lines[1].Text.Should().Be("§eNow: §f1.2M coins/h over the last 10 min");
    }

    [Test]
    public void ThenLineShowsTheNextOpenStep()
    {
        var lines = Render(Snapshot(Composter())).Lines;

        lines[2].Text.Should().Be("§7Then: Open the composter");
    }

    [Test]
    public void NoThenLineOnTheLastStep()
    {
        var focus = Composter();
        focus.Steps[0].Status = "done";

        var lines = Render(Snapshot(focus, false, Next())).Lines;

        lines.Select(l => l.Text).Should().NotContain(t => t.StartsWith("§7Then:"));
    }

    [Test]
    public void OnlyTheFirstQueueEntryBecomesTheNextTaskLine()
    {
        var lines = Render(Snapshot(Composter(), false, Next("Forge is ready"), Next("Kat is done"))).Lines;

        var next = lines.Where(l => l.Text.StartsWith("§7Next task:")).ToList();
        next.Should().ContainSingle();
        next[0].Text.Should().Be("§7Next task: §fForge is ready §a+90,000 §8· §b1–2 min");
        next[0].OnClick.Should().Be("/cofl op focus forge forge:collect");
    }

    [Test]
    public void EmptyQueueHasNoNextTaskLine()
    {
        Render(Snapshot(Composter())).Lines.Select(l => l.Text).Should().NotContain(t => t.StartsWith("§7Next task:"));
    }

    [Test]
    public void ControlRowHasPartsAndAFallbackForOldMods()
    {
        var row = Render(Snapshot(Composter())).Lines.Last();
        var json = JObject.Parse(JsonConvert.SerializeObject(row));

        row.OnClick.Should().Be("/cofl op more composter composter:collect");
        row.Hover.Should().Be("Click for skip, snooze and more");
        var parts = (JArray)json["parts"];
        parts.Where(p => p["onClick"] != null && p["onClick"].Type != JTokenType.Null).Select(p => (string)p["onClick"]).Should().Equal(
            "/cofl op skip composter composter:collect",
            "/cofl op snooze composter composter:collect 2h",
            "/cofl op more composter composter:collect");
        parts.Select(p => (string)p["text"]).Should().Contain(new[] { "§c[Skip]", "§e[Snooze 2h]", "§7[More]" });
        ((string)json["text"]).Should().Be("§c[Skip] §e[Snooze 2h] §7[More]");
    }

    private static Recommendation WithActions(params string[] ids)
    {
        var focus = Composter();
        focus.Kind = "minion_collect";
        focus.Id = "minion_collect:all";
        focus.Actions = ids.Select(id => new RecommendationAction(id, "label", $"hover of {id}")).ToList();
        return focus;
    }

    private static List<(string Text, string Click, string Hover)> ControlParts(FocusSnapshot snapshot)
    {
        var json = JObject.Parse(JsonConvert.SerializeObject(Render(snapshot).Lines.Last()));
        return ((JArray)json["parts"]).Where(p => (string)p["text"] != " ")
            .Select(p => ((string)p["text"], (string)p["onClick"], (string)p["hover"])).ToList();
    }

    [Test]
    public void UntilDerpyActionAddsItsButtonBetweenSnoozeAndMore()
    {
        var parts = ControlParts(Snapshot(WithActions("until_derpy")));

        parts.Select(p => p.Text).Should().Equal("§c[Skip]", "§e[Snooze 2h]", "§b[Until Derpy]", "§7[More]");
        parts[2].Click.Should().Be("/cofl op derpy minion_collect");
        parts[2].Hover.Should().Be("hover of until_derpy");
    }

    [Test]
    public void ResumeCollectActionAddsCollectAllWithTheUndoCommand()
    {
        var parts = ControlParts(Snapshot(WithActions("resume_collect")));

        parts.Select(p => p.Text).Should().Contain("§a[Collect all]");
        parts.Single(p => p.Text == "§a[Collect all]").Click.Should().Be("/cofl op undo minion_collect minion_collect:until_derpy");
    }

    [Test]
    public void UnknownActionsAreIgnoredAndOnlyOneExtraButtonIsShown()
    {
        ControlParts(Snapshot(WithActions("something_new"))).Select(p => p.Text).Should().Equal("§c[Skip]", "§e[Snooze 2h]", "§7[More]");

        var parts = ControlParts(Snapshot(WithActions("something_new", "until_derpy", "resume_collect")));

        parts.Select(p => p.Text).Should().Equal("§c[Skip]", "§e[Snooze 2h]", "§b[Until Derpy]", "§7[More]");
    }

    [Test]
    public void ActionButtonsKeepTheDisplayWithinFiveLinesAndClicksSingleLine()
    {
        var display = Render(Snapshot(WithActions("until_derpy"), true, Next(), Next("x"), Next("y")));

        display.Lines.Should().HaveCount(5);
        ControlParts(Snapshot(WithActions("until_derpy", "resume_collect"))).Select(p => p.Click)
            .Should().OnlyContain(c => c == null || (c.Length <= 256 && !c.Contains('\n') && c.StartsWith("/")));
    }

    [Test]
    public void AtMostFiveLines()
    {
        Render(Snapshot(Composter(), true, Next(), Next("x"), Next("y"))).Lines.Should().HaveCount(5);
    }

    [Test]
    public void NoFocusShowsOneIdleLine([Values(null, "idle")] string status)
    {
        var display = Render(new FocusSnapshot { Status = status ?? "idle" });

        display.Lines.Should().ContainSingle().Which.Text.Should().Contain("Nothing worth doing right now");
        display.Id.Should().Be(3);
        display.Ttl.Should().Be(600);
    }

    [Test]
    public void UnavailableFocus_SaysItIsWorking_NotThatThereIsNothingToDo()
    {
        var snapshot = new FocusSnapshot { Status = "unavailable" };

        var display = Render(snapshot);

        display.Lines.Should().ContainSingle().Which.Text.Should().Be("§7Working out your next step…");
        GuideDisplayRenderer.Summary(snapshot, p => p.ToString()).Should().NotContain("nothing");
    }

    [Test]
    public void UnavailableFocus_AfterTheRetriesRanOut_SaysThereIsNoAdviceInsteadOfWorking()
    {
        var snapshot = new FocusSnapshot { Status = "unavailable" };

        var display = GuideDisplayRenderer.Render(snapshot, p => p.ToString(), retriesExhausted: true);

        display.Lines.Should().ContainSingle().Which.Text.Should().Be("§7No advice right now – it updates as you play");
        GuideDisplayRenderer.Summary(snapshot, p => p.ToString(), retriesExhausted: true).Should().Be("nothing right now");
    }

    [Test]
    public void SnapshotWithoutStatusAndFocus_IsTreatedAsUnavailable_LikeTheRefresherDoes()
    {
        var snapshot = new FocusSnapshot { Status = null };

        GuideRefresher.IsUnavailable(snapshot).Should().BeTrue();
        Render(snapshot).Lines.Should().ContainSingle().Which.Text.Should().Be(GuideDisplayRenderer.WorkingText);
    }

    [Test]
    public void Summary_OfAPassiveFocus_UsesThePassiveSegment()
    {
        var snapshot = Snapshot(Kat(profit: 4_200_000));

        var summary = GuideDisplayRenderer.Summary(snapshot, Format);

        summary.Should().Contain("passive").And.Contain("for 2–3 min");
    }

    [Test]
    public void FinishedPinOffersUnpin()
    {
        var display = Render(new FocusSnapshot { Pinned = true, Status = "done" });

        display.Lines.Should().ContainSingle().Which.OnClick.Should().Be("/cofl op unpin");
    }

    [Test]
    public void HashChangesWithContent()
    {
        var a = GuideDisplayRenderer.Hash(Render(Snapshot(Composter())));
        var b = GuideDisplayRenderer.Hash(Render(Snapshot(Composter(profit: 1))));

        a.Should().NotBe(b);
        a.Should().Be(GuideDisplayRenderer.Hash(Render(Snapshot(Composter()))));
    }

    [TestCase("composter:collect;/warp"), TestCase("a\nb"), TestCase("composter:collect\n"), TestCase("")]
    public void UnsafeIdsGetNoControlRowAndNoFocusClick(string badId)
    {
        var focus = Composter();
        focus.Id = badId;
        var next = Next();
        next.Id = badId;

        var lines = Render(Snapshot(focus, false, next)).Lines;

        lines.Should().NotContain(l => l.Parts != null, "no control row");
        lines.Select(l => l.OnClick).Should().NotContain(c => c != null && c.Contains(" focus ") || c != null && c.Contains(" skip "));
        lines.Should().Contain(l => l.Text.StartsWith("§7Next task:") && l.OnClick == null);
    }

    [Test]
    public void IdsWithSpacesAndColonsAreKept()
    {
        var focus = Composter();
        focus.Id = "active_task:Mithril Mining";

        Render(Snapshot(focus)).Lines.Should().Contain(l => l.Parts != null);
    }

    [TestCase("/warp garden", "/warp garden"), TestCase("warp garden", null), TestCase("/warp\ngarden", null), TestCase("", null), TestCase(null, null)]
    public void OnlySingleLineCommandsFromTheServerAreClickable(string command, string expected)
    {
        var focus = Composter();
        focus.Steps[0].OnClick = command;

        var now = Render(Snapshot(focus)).Lines[1];

        now.OnClick.Should().Be(expected);
        if (expected == null)
            now.Hover.Should().Be("Moves on by itself once the game shows it is done");
    }

    [Test]
    public void OverlongServerCommandsAreNotClickable()
    {
        var focus = Composter();
        focus.Steps[0].OnClick = "/" + new string('a', 256);

        Render(Snapshot(focus)).Lines[1].OnClick.Should().BeNull();
    }
}
