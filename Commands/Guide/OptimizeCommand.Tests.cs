using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Filter;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static Coflnet.Sky.ModCommands.Tests.ModSessionLifesycleTests;

namespace Coflnet.Sky.Commands.MC;

[NonParallelizable]
public class OptimizeCommandTests
{
    private const string Player = "Ekwav";
    private bool devModeBefore;
    private CommandSocket socket = null!;
    private Mock<IRecommendationApi> api = null!;
    private Mock<IAccountTierManager> tier = null!;

    private sealed class CommandSocket : TestSocket
    {
        private readonly Dictionary<Type, object> services = new();
        public readonly List<ChatPart[]> Dialogs = new();
        public readonly List<string> Executed = new();
        public void AddService<T>(T service) where T : class => services[typeof(T)] = service;
        public override T GetService<T>() => services.TryGetValue(typeof(T), out var service) ? (T)service : Mock.Of<T>();
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            var parts = creation(new SocketDialogBuilder(this)).Build();
            lock (Dialogs)
                Dialogs.Add(parts);
        }
        public int DialogCount { get { lock (Dialogs) return Dialogs.Count; } }
        public string DialogText(int index) { lock (Dialogs) return string.Concat(Dialogs[index].Select(p => p.text)); }
        public override void ExecuteCommand(string command) => Executed.Add(command);
        public override void Send(Response response) { }
        public void SetupVersion(string version)
            => typeof(MinecraftSocket).GetProperty(nameof(Version))!.GetSetMethod(true)!.Invoke(this, new object[] { version });
        public string AllText => string.Join("\n", Snapshot().SelectMany(m => m).Select(p => p.text));
        public IEnumerable<ChatPart> AllParts => Snapshot().SelectMany(m => m);
        /// <summary>A copy taken under the locks, so background follow-ups never modify what a test enumerates.</summary>
        private List<ChatPart[]> Snapshot()
        {
            lock (Messages)
                lock (Dialogs)
                    return Messages.Concat(Dialogs).ToList();
        }
    }

    private sealed class Session : ModSessionLifesycle
    {
        public Session(MinecraftSocket socket) : base(socket) { }
        protected override Task SubToSettings(string userId) => Task.CompletedTask;
        protected override void UpdateSettings(FlipSettings settings) { }
    }

    private sealed class FakeChoiceStore : IGuideChoiceStore
    {
        public GuideChoice Remembered;
        public GuideChoice? Saved;
        public int Loads;
        public int Saves;
        public Task<GuideChoice> LoadChoice()
        {
            Loads++;
            return Task.FromResult(Remembered);
        }
        public Task SaveChoice(GuideChoice choice)
        {
            Saved = choice;
            Saves++;
            return Task.CompletedTask;
        }
    }

    private FakeChoiceStore choiceStore = null!;

    private void InstallGuide(GuideChoice remembered = GuideChoice.Unset)
    {
        choiceStore = new FakeChoiceStore { Remembered = remembered };
        var slot = new GuideSlot(socket, () => GuideGate.IsActive(socket));
        socket.SessionInfo.Guide = new GuideSession(slot,
            new GuideRefresher(socket, slot, () => socket.GetService<RecommendationService>(), () => GuideGate.IsActive(socket)), choiceStore);
    }

    [SetUp]
    public void Setup()
    {
        devModeBefore = MinecraftSocket.IsDevMode;
        MinecraftSocket.IsDevMode = false;
        DiHandler.ResetProvider();
        var flipTracking = Mock.Of<IFlipTrackingService>();
        DiHandler.OverrideService<IIsSold, IIsSold>(Mock.Of<IIsSold>());
        DiHandler.OverrideService<IDelayExemptList, IDelayExemptList>(new DelayExemptionList());
        DiHandler.OverrideService<IFlipTrackingService, IFlipTrackingService>(flipTracking);
        DiHandler.OverrideService<IFlipReceiveTracker, IFlipTrackingService>(flipTracking);
        DiHandler.OverrideService<FilterEngine, FilterEngine>(new FilterEngine(Mock.Of<INBT>()));
        DiHandler.OverrideService<FlipperService, FlipperService>(new FlipperService(null, NullLogger<FlipperService>.Instance));
        socket = new CommandSocket();
        var session = new Session(socket);
        socket.SetLifecycle(session);
        session.UserId = SelfUpdatingValue<string>.CreateNoUpdate("1");
        tier = new Mock<IAccountTierManager>();
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.PREMIUM_PLUS);
        tier.Setup(t => t.HasAtLeast(It.IsAny<AccountTier>())).Returns(true);
        session.TierManager = tier.Object;
        socket.SessionInfo.McName = Player;
        socket.SessionInfo.VerifiedMc = true;
        api = new Mock<IRecommendationApi>();
        socket.AddService(new RecommendationService(api.Object, NullLogger<RecommendationService>.Instance));
        socket.SetupVersion("2.0.0");
        InstallGuide();
    }

    [TearDown]
    public void Restore()
    {
        MinecraftSocket.IsDevMode = devModeBefore;
        socket.SessionInfo.Guide?.Close(); // ends refine loops still waiting, so none outlives its test
    }

    private Task Run(string args) => new OptimizeCommand().Execute(socket, $"\"{args}\"");

    private void SetupPreferenceWrite(string kind, string itemId, Action<RecommendationPreferenceUpdate> capture)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(Player, kind, itemId,
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .Callback<string, string, string, RecommendationPreferenceUpdate, int, CancellationToken>((_, _, _, body, _, _) => capture(body))
            .ReturnsAsync(new RecommendationPreferences());
    }

    [Test]
    public async Task NonPremPlusUsersGetThePurchasePrompt()
    {
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.PREMIUM);

        await Run("skip forge forge:collect");

        socket.AllText.Should().Contain("premium plus");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl purchase premium_plus" || (p.onClick ?? "").Contains("premium_plus"));
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task SkipSnoozesTheItemForThirtyMinutes()
    {
        RecommendationPreferenceUpdate body = null;
        SetupPreferenceWrite("forge", "forge:collect", b => body = b);

        await Run("skip forge forge:collect");

        body.SnoozeMinutes.Should().Be(30);
        body.Disabled.Should().BeFalse();
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op undo forge forge:collect");
    }

    [Test]
    public async Task SnoozeParsesTheDurationAndKeepsSpacesInTheItemId()
    {
        RecommendationPreferenceUpdate body = null;
        SetupPreferenceWrite("active_task", "active_task:Mithril Mining", b => body = b);

        await Run("snooze active_task active_task:Mithril Mining 2h");

        body.SnoozeMinutes.Should().Be(120);
    }

    [Test]
    public async Task AnInvalidDurationWritesNothing()
    {
        await Run("snooze forge forge:collect soon");

        socket.AllText.Should().Contain("duration");
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task UnverifiedAccountsCannotWritePreferencesOrFocus([Values("skip forge forge:collect", "snooze forge forge:collect 2h",
        "disable forge", "enable forge", "focus forge forge:collect", "unpin", "undo forge forge:collect")] string command)
    {
        socket.SessionInfo.VerifiedMc = false;

        await Run(command);

        api.VerifyNoOtherCalls();
        socket.AllText.Should().Contain("verified");
    }

    [Test]
    public async Task UnverifiedAccountsCannotReadThePlan([Values("", "more forge forge:collect", "settings", "walk forge forge:collect")] string command)
    {
        socket.SessionInfo.VerifiedMc = false;

        await Run(command);

        api.VerifyNoOtherCalls();
        socket.Messages.Should().ContainSingle().Which.Should().ContainSingle().Which.onClick.Should().Be("/cofl verify");
        socket.AllText.Should().Contain("verified Minecraft account");
    }

    [Test]
    public async Task FocusPinsAndTellsTheUser()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.Is<FocusPin>(p => p.Kind == "forge" && p.ItemId == "forge:collect"),
                0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Pinned = true, Status = "ok", Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge is ready" } });

        await Run("focus forge forge:collect");

        socket.AllText.Should().Contain("Forge is ready");
    }

    [Test]
    public async Task DisableWritesTheKindAndOffersAnUndo()
    {
        api.Setup(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<RecommendationKindInfo> { new() { Kind = "kat", DisplayName = "Kat upgrades" } });
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindPutAsync(Player, "kat", It.Is<RecommendationPreferenceUpdate>(u => u.Disabled),
            0, It.IsAny<CancellationToken>())).ReturnsAsync(new RecommendationPreferences());

        await Run("disable kat");

        socket.AllText.Should().Contain("Kat upgrades");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op enable kat");
    }

    [Test]
    public async Task MoreMenuOffersTheChoices()
    {
        api.Setup(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<RecommendationKindInfo> { new() { Kind = "forge", DisplayName = "Forge" } });
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot
            {
                Pinned = true, Status = "ok",
                Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge is ready", StartAsGoal = "/cofl goal add X" }
            });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPlan { Suppressed = new List<SuppressedRecommendation> { new(), new() } });

        await Run("more forge forge:collect");

        var clicks = socket.AllParts.Select(p => p.onClick).Where(c => c != null).ToList();
        clicks.Should().Contain(new[]
        {
            "/cofl op snooze forge forge:collect 1d", "/cofl op disable forge", "/cofl op walk forge forge:collect",
            "/cofl op unpin", "/cofl op settings", "/cofl op hide", "/cofl op close"
        });
        socket.AllText.Should().Contain("Never suggest Forge").And.Contain("2 hidden");
        clicks.Should().NotContain("/cofl op goals", "there are no goals");
    }

    [Test]
    public async Task MoreMenuOmitsWalkAndUnpinWhenNotApplicable()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "ok", Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge" } });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(new RecommendationPlan());

        await Run("more forge forge:collect");

        var clicks = socket.AllParts.Select(p => p.onClick).Where(c => c != null).ToList();
        clicks.Should().NotContain(c => c.Contains(" walk ") || c.EndsWith(" unpin") || c.EndsWith(" settings"));
    }

    [Test]
    public async Task WalkRunsTheGoalCommandOfTheRecommendation()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot
            {
                Status = "ok",
                Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge", StartAsGoal = "/cofl goal add HYPERION" }
            });

        await Run("walk forge forge:collect");

        socket.Executed.Should().Equal("/cofl goal add HYPERION");
    }

    [Test]
    public async Task WalkRefusesCommandsThatAreNotGoalCommands()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot
            {
                Status = "ok",
                Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge", StartAsGoal = "/cofl set x" }
            });

        await Run("walk forge forge:collect");

        socket.Executed.Should().BeEmpty();
    }

    [Test]
    public async Task WithoutGoalsTheGoalsSwitchSaysSo()
    {
        await Run("goals");

        socket.AllText.Should().Contain("no goals");
    }

    [Test]
    public void BothCommandNamesAreRegisteredToTheSameCommand()
    {
        MinecraftSocket.Commands["optimize"].Should().BeOfType<OptimizeCommand>();
        MinecraftSocket.Commands["op"].Should().BeSameAs(MinecraftSocket.Commands["optimize"]);
    }

    [Test]
    public void PlanViewListsEverythingAndOffersUndoForHiddenEntries()
    {
        var plan = new RecommendationPlan
        {
            Checklist = new() { new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Kat is done", Value = new ValueEstimate { OneOffProfit = 5 } } },
            ActiveTask = new Recommendation { Kind = "active_task", Id = "active_task:Mithril", Title = "Mine Mithril" },
            Companions = new() { new Recommendation { Kind = "companion", Id = "companion:pet", Title = "Use the mining pet" } },
            Investments = new() { new Recommendation { Kind = "investment", Id = "investment:x", Title = "Buy X", Value = new ValueEstimate { PaybackHours = 5 } } },
            Scans = new() { new Recommendation { Kind = "scan", Id = "scan:minions", Title = "Open each minion" } },
            Suppressed = new()
            {
                new SuppressedRecommendation { Kind = "forge", ItemId = "forge:collect", Title = "Forge is ready", Reason = "snoozed", SnoozedUntil = new DateTime(2026, 12, 5, 14, 0, 0, DateTimeKind.Utc) },
                new SuppressedRecommendation { Kind = "composter", ItemId = "", Title = "Composter", Reason = "disabled" }
            }
        };

        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, d => d.ToString("N0")).Build();

        var text = string.Concat(parts.Select(p => p.text));
        text.Should().Contain("Kat is done").And.Contain("Mine Mithril").And.Contain("Use the mining pet").And.Contain("payback 5h")
            .And.Contain("Open each minion").And.Contain("Dec 5 14:00 UTC");
        parts.Select(p => p.onClick).Should().Contain(new[] { "/cofl op undo forge forge:collect", "/cofl op enable composter" });
    }

    [Test]
    public void ParseKeepsTheItemIdAndTheDurationApart()
    {
        OptimizeArguments.Parse("snooze forge forge:collect 2h").Should().Be(new OptimizeArguments("snooze", "forge", "forge:collect", "2h"));
        OptimizeArguments.Parse("focus active_task active_task:Mithril Mining").Should()
            .Be(new OptimizeArguments("focus", "active_task", "active_task:Mithril Mining", ""));
        OptimizeArguments.Parse("").Verb.Should().BeEmpty();
        OptimizeArguments.Parse("SNOOZE forge 1d").Should().Be(new OptimizeArguments("snooze", "forge", "", "1d"));
    }

    [TestCase("30m", 30), TestCase("2h", 120), TestCase("1d", 1440), TestCase("45", 45), TestCase("90d", 129600)]
    public void DurationsAreParsedToMinutes(string text, int minutes)
        => OptimizeArguments.ParseDuration(text)!.Value.TotalMinutes.Should().Be(minutes);

    [TestCase("soon"), TestCase("0m"), TestCase("91d"), TestCase(""), TestCase("-5m")]
    public void InvalidDurationsAreRejected(string text) => OptimizeArguments.ParseDuration(text).Should().BeNull();

    [Test]
    public async Task APinAnswerWithoutAFocusStillConfirms()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FocusSnapshot)null);

        await Run("focus forge forge:collect");

        socket.AllText.Should().Contain("Focused on").And.Contain("forge");
    }

    [Test]
    public async Task PartialAnswersStillShowTheMoreMenuAndSettings()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync((FocusSnapshot)null);
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync((RecommendationPlan)null);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences { Entries = null });

        await Run("more forge forge:collect");
        await Run("settings");
        await Run("");

        socket.AllText.Should().Contain("Close").And.Contain("Nothing is hidden").And.Contain("Nothing worth doing right now");
    }

    [Test]
    public void UnsafeIdsGetNoClickInThePlanAndNoUndo()
    {
        var plan = new RecommendationPlan
        {
            Checklist = new() { new Recommendation { Kind = "kat", Id = "kat:x;/op me", Title = "Kat" } },
            Suppressed = new() { new SuppressedRecommendation { Kind = "kat", ItemId = "kat:x\ny", Title = "Hidden", Reason = null } }
        };

        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, d => d.ToString()).Build();

        parts.Select(p => p.onClick).Should().NotContain(c => c != null && c.Contains("op me"));
        parts.Select(p => p.onClick).Should().NotContain(c => c != null && c.Contains(" undo "));
        parts.Single(p => p.text.Contains("- §7Hidden")).text.Should().Contain("hidden");
    }

    [Test]
    public void ABrokenTickNeverBreaksThePing()
    {
        var slot = new GuideSlot(socket, () => throw new InvalidOperationException("tier lookup failed"));
        socket.SessionInfo.Guide = new GuideSession(slot, new GuideRefresher(socket, slot, () => null, () => false));
        socket.SetupVersion("2.0.0");

        var tick = () => ((ModSessionLifesycle)socket.sessionLifesycle).TickGuide();

        tick.Should().NotThrow();
    }

    [Test]
    public async Task TheBareCommandOptsIn()
    {
        GuideGate.IsActive(socket).Should().BeFalse("nobody opted in yet");

        await Run("");

        socket.SessionInfo.Guide!.Choice.Should().Be(GuideChoice.On);
        choiceStore.Saved.Should().Be(GuideChoice.On);
        GuideGate.IsActive(socket).Should().BeTrue();
    }

    [Test]
    public async Task AnySubcommandOptsIn()
    {
        await Run("goals");

        socket.SessionInfo.Guide!.Choice.Should().Be(GuideChoice.On);
    }

    [Test]
    public async Task OnOptsInExplicitly()
    {
        await Run("on");

        choiceStore.Saved.Should().Be(GuideChoice.On);
        socket.AllText.Should().Contain("Advisor display on");
    }

    [TestCase("off")]
    [TestCase("hide")]
    public async Task OffAndHideOptOutAndSwitchTheDisplayOff(string verb)
    {
        await socket.SessionInfo.Guide!.SetChoice(GuideChoice.On);

        await Run(verb);

        socket.SessionInfo.Guide!.Choice.Should().Be(GuideChoice.Off);
        choiceStore.Saved.Should().Be(GuideChoice.Off);
        GuideGate.IsActive(socket).Should().BeFalse();
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task RunningTheCommandAgainAfterOffOptsBackIn()
    {
        await Run("off");
        GuideGate.IsActive(socket).Should().BeFalse();

        await Run("");

        socket.SessionInfo.Guide!.Choice.Should().Be(GuideChoice.On);
        choiceStore.Saved.Should().Be(GuideChoice.On);
        GuideGate.IsActive(socket).Should().BeTrue();
    }

    [Test]
    public async Task OptingInAgainWritesNothing()
    {
        await Run("");
        await Run("");

        choiceStore.Saves.Should().Be(1);
    }

    [Test]
    public async Task OptingInClearsTheOldHideSetting()
    {
        socket.sessionLifesycle.FlipSettings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(new FlipSettings { ModSettings = new ModSettings { HideAdvisorDisplay = true } });

        await Run("");

        socket.Settings.ModSettings.HideAdvisorDisplay.Should().BeFalse();
    }

    [Test]
    public async Task OptedOutUsersOnAnOldModStillGetTheChatView()
    {
        socket.SetupVersion("1.0.0");
        InstallGuide(GuideChoice.Off);
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPlan { Checklist = new() { new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Kat is done" } } });

        await Run("");

        socket.AllText.Should().Contain("Kat is done");
    }

    [Test]
    public async Task SessionsThatNeverOptedInMakeNoRecommendationCallsOnActivityOrTick()
    {
        var activity = new ChatBatchCommand();

        for (var i = 0; i < 3; i++)
        {
            GuideSession.NotifyActivity(socket, activity);
            await socket.SessionInfo.Guide!.EnsureChoiceLoaded();
            ((ModSessionLifesycle)socket.sessionLifesycle).TickGuide();
            await socket.SessionInfo.Guide.Refresher.Idle;
        }

        api.VerifyNoOtherCalls();
        choiceStore.Saves.Should().Be(0);
        choiceStore.Loads.Should().Be(1, "the choice is read once per login");
        socket.SessionInfo.Guide!.Choice.Should().Be(GuideChoice.Unset);
    }

    [Test]
    public async Task ARememberedOptInActivatesTheSessionOnActivity()
    {
        InstallGuide(GuideChoice.On);

        GuideSession.NotifyActivity(socket, new ChatBatchCommand());
        await socket.SessionInfo.Guide!.EnsureChoiceLoaded();

        GuideGate.IsActive(socket).Should().BeTrue();
        choiceStore.Saves.Should().Be(0);
    }

    [Test]
    public async Task ARememberedOptOutKeepsTheSessionInactive()
    {
        InstallGuide(GuideChoice.Off);

        GuideSession.NotifyActivity(socket, new ChatBatchCommand());
        await socket.SessionInfo.Guide!.EnsureChoiceLoaded();

        GuideGate.IsActive(socket).Should().BeFalse();
    }

    private GuideSession Guide => socket.SessionInfo.Guide!;

    private static RecommendationPlan PendingPlan() => new()
    {
        Checklist = new() { new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Kat is done" } },
        ProviderStatus = new() { new RecommendationProviderStatus { Provider = "active_task", State = GuideRefresher.PendingState } }
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(5);
        condition().Should().BeTrue();
    }

    private void SetupPlans(params Func<Task<RecommendationPlan>>[] answers)
    {
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .Returns(() => answers[Math.Min(reads++, answers.Length - 1)]());
    }

    [Test]
    public async Task APendingPlan_ShowsWhatIsReady_AndSendsTheRestWithoutARerun()
    {
        Guide.PlanRefineDelay = TimeSpan.FromMilliseconds(1);
        var refined = new RecommendationPlan { ActiveTask = new Recommendation { Kind = "active_task", Id = "active_task:Mithril", Title = "Mine Mithril" } };
        SetupPlans(() => Task.FromResult(PendingPlan()), () => Task.FromResult(refined));

        await Run("");

        var first = socket.DialogText(0);
        first.Should().Contain("Kat is done").And.Contain(OptimizePlanView.CalculatingText);
        await WaitFor(() => socket.DialogCount == 2);
        socket.DialogText(1).Should().Contain("Mine Mithril");
    }

    [Test]
    public async Task APlanThatStaysPending_EndsWithAHintInsteadOfWaitingForever()
    {
        Guide.PlanRefineDelay = TimeSpan.FromMilliseconds(1);
        Guide.PlanRefineAttempts = 2;
        SetupPlans(() => Task.FromResult(PendingPlan()));

        await Run("");

        await WaitFor(() => socket.AllText.Contains("still being calculated"));
        socket.DialogCount.Should().Be(1);
    }

    [Test]
    public async Task ClosingTheSession_EndsAWaitingRefinement()
    {
        Guide.PlanRefineDelay = TimeSpan.FromMinutes(5);
        var reads = 0;
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { Interlocked.Increment(ref reads); return PendingPlan(); });

        await Run("");
        Guide.Close();
        await Task.Delay(100);

        reads.Should().Be(1, "the follow-up waits on the session's token and ends with it");
        socket.AllText.Should().NotContain("still being calculated");
    }

    [Test]
    public async Task TheCommandAnswersRightAway_WhileTheRefinedPlanHangs()
    {
        Guide.PlanRefineDelay = TimeSpan.FromMilliseconds(1);
        var hanging = new TaskCompletionSource<RecommendationPlan>();
        SetupPlans(() => Task.FromResult(PendingPlan()), () => hanging.Task);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Run("");

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
        socket.AllText.Should().Contain("Kat is done");
        hanging.SetResult(new RecommendationPlan());
    }

    [Test]
    public void AFinishedPlan_HasNoCalculatingMarker()
    {
        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, new RecommendationPlan(), d => d.ToString("N0")).Build();

        string.Concat(parts.Select(p => p.text)).Should().NotContain(OptimizePlanView.CalculatingText).And.Contain(GuideDisplayRenderer.IdleText);
    }

    private ModUserChannel.UserMessage FocusChanged(long revision) => new()
    {
        Kind = ModUserChannel.FocusChangedKind,
        MinecraftUuid = "0123456789abcdef0123456789abcdef",
        Revision = revision
    };

    [Test]
    public async Task AFocusChangedPush_RefreshesTheActiveAdvisorRightAway()
    {
        socket.SessionInfo.McUuid = "01234567-89ab-cdef-0123-456789abcdef";
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Revision = 7, Status = "ok", Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Claim the Forge" } });
        await socket.SessionInfo.Guide!.SetChoice(GuideChoice.On);

        ModUserMessageHandler.HandleUserMessage(socket, FocusChanged(7)).Should().BeTrue();
        await socket.SessionInfo.Guide.Refresher.Idle;

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AFocusChangedPush_ForASessionThatDidNotOptIn_CallsNothing()
    {
        socket.SessionInfo.McUuid = "0123456789abcdef0123456789abcdef";

        ModUserMessageHandler.HandleUserMessage(socket, FocusChanged(7)).Should().BeTrue();
        await socket.SessionInfo.Guide!.Refresher.Idle;

        api.VerifyNoOtherCalls();
    }
}
