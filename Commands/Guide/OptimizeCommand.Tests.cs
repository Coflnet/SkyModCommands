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
    private Mock<IMethodClaims> claims;
    private Mock<IAccountTierManager> tier = null!;

    private sealed class CommandSocket : TestSocket
    {
        private readonly Dictionary<Type, object> services = new();
        public readonly List<ChatPart[]> Dialogs = new();
        public readonly List<string> Executed = new();
        public bool Closed;
        public override bool IsClosed => Closed;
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
        public bool ThrowOnExecute;
        public override void ExecuteCommand(string command)
        {
            if (ThrowOnExecute)
                throw new InvalidOperationException("socket closed");
            Executed.Add(command);
        }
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

    private void InstallGuide(GuideChoice remembered = GuideChoice.Unset, Func<DateTime>? clock = null)
    {
        choiceStore = new FakeChoiceStore { Remembered = remembered };
        var slot = new GuideSlot(socket, () => GuideGate.IsActive(socket));
        socket.SessionInfo.Guide = new GuideSession(slot,
            new GuideRefresher(socket, slot, () => socket.GetService<RecommendationService>(), () => GuideGate.IsActive(socket), clock), choiceStore);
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
        tier.SetupGet(t => t.LastCalculatedExpiresAt).Returns(DateTime.UtcNow.AddDays(1));
        tier.Setup(t => t.HasAtLeast(It.IsAny<AccountTier>())).Returns(true);
        session.TierManager = tier.Object;
        socket.SessionInfo.McName = Player;
        socket.SessionInfo.VerifiedMc = true;
        api = new Mock<IRecommendationApi>();
        claims = new Mock<IMethodClaims>();
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string>());
        socket.AddService(claims.Object);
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
    public async Task BelowPremiumUsersGetThePurchasePrompt()
    {
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.STARTER_PREMIUM);

        await Run("skip forge forge:collect");

        socket.AllText.Should().Contain("premium user");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl purchase premium" || (p.onClick ?? "").Contains("purchase premium"));
        api.VerifyNoOtherCalls();
    }

    private void Premium()
    {
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.PREMIUM);
        tier.Setup(t => t.HasAtLeast(It.IsAny<AccountTier>())).Returns<AccountTier>(t => t <= AccountTier.PREMIUM);
    }

    private static Recommendation Mining() => new()
    {
        Kind = "active_task", Id = "active_task:Mithril Mining", Title = "Mine Mithril", TaskName = "Mithril Mining",
        Steps = [new() { Text = "Go to the mines" }]
    };

    private static RecommendationPlan MiningPlan() => new()
    {
        ActiveTask = Mining(),
        ActiveTaskAlternatives = [new() { Kind = "active_task", Id = "active_task:Wheat", Title = "Farm wheat", TaskName = "Wheat" }],
        Companions = [new() { Kind = "pet_companion", Id = "pet_companion:Mithril Mining", Title = "Pet for mining" }],
        Investments = [
            new() { Kind = "upgrade_stat", Id = "upgrade_stat:Mithril Mining:x", Title = "Buy a drill", TaskName = "Mithril Mining" },
            new() { Kind = "upgrade_modifier", Id = "upgrade_modifier:Mithril Mining:x", Title = "Reforge drill" },
            new() { Kind = "task_unlock", Id = "task_unlock:Mithril Mining", Title = "Unlock mines" },
            new() { Kind = "minion_setup", Id = "minion_setup:fuel", Title = "Refuel minions" }
        ],
        Scans = [new() { Kind = "upgrade_stat", Id = "upgrade_stat:scan", Title = "Scan stats", TaskName = "Mithril Mining" }],
        Suppressed = [new() { Kind = "upgrade_modifier", ItemId = "upgrade_modifier:Mithril Mining:y", Title = "Hidden drill", Reason = "disabled" }]
    };

    [Test]
    public async Task PremiumGetsAdvisorAndNormalInvestmentsWithoutTheUpgradeSystem()
    {
        Premium();
        SetupPlans(() => Task.FromResult(MiningPlan()));

        await Run("");

        GuideGate.IsActive(socket).Should().BeTrue();
        socket.AllText.Should().Contain("Mine Mithril").And.Contain("Refuel minions").And.Contain("Pet for mining")
            .And.NotContain("drill").And.NotContain("Unlock mines").And.NotContain("Scan stats").And.NotContain("[Claim]");
        socket.AllParts.Should().NotContain(p => (p.onClick ?? "").Contains("upgrade_"));
    }

    [Test]
    public async Task MinionUpgradesShowOnlySetupAdviceAndStepsWithoutEnablingTheAdvisor()
    {
        Premium();
        socket.SessionInfo.McUuid = Guid.NewGuid().ToString("N");
        var plan = MiningPlan();
        var upgrade = plan.Investments.Single(i => i.Kind == "minion_setup");
        upgrade.Type = "investment";
        upgrade.Value = new() { CoinsPerHour = 900, RateBasis = "wall_hour", PaybackHours = 10, UpfrontCost = 9000 };
        upgrade.Summary = "9k one-off";
        upgrade.Steps = [new() { Text = "Add an enchanted lava bucket" }];
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(socket.SessionInfo.McUuid, 0, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        var command = new MinionCommand();

        await command.Execute(socket, "\"upgrades\"");

        socket.AllText.Should().Contain("sell-offer estimates").And.Contain("Refuel minions").And.Contain("+900/h").And.Contain("payback 10h")
            .And.NotContain("drill").And.NotContain("Mine Mithril");
        var row = socket.AllParts.Single(p => p.text.Contains("Refuel minions"));
        row.hover.Should().Contain("9k one-off");
        row.onClick.Should().Be("/cofl minion upgrades minion_setup:fuel");
        await command.Execute(socket, "\"upgrades minion_setup:fuel\"");
        socket.AllText.Should().Contain("Add an enchanted lava bucket");
        choiceStore.Saves.Should().Be(0);
    }

    [TestCase(false, "Verify your Minecraft account", "/cofl verify")]
    [TestCase(true, "premium user", "/cofl purchase premium")]
    public async Task MinionUpgradesRequireVerifiedPremiumBeforeReadingThePlan(bool verified, string message, string action)
    {
        socket.SessionInfo.VerifiedMc = verified;
        if (verified)
            tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.STARTER_PREMIUM);

        await new MinionCommand().Execute(socket, "\"upgrades\"");

        socket.AllText.Should().ContainEquivalentOf(message);
        socket.AllParts.Should().Contain(p => p.onClick == action);
        api.VerifyNoOtherCalls();
    }

    [TestCase("pending", null, "Calculating", "/cofl minion upgrades")]
    [TestCase("timeout", null, "Retry", "/cofl minion upgrades")]
    [TestCase("ok", null, "No upgrades", "/cofl minion upgrades")]
    [TestCase("ok", "minion_scan", "Open each minion", "/is")]
    [TestCase("ok", "minion_collect", "Open each minion", "/is")]
    public async Task MinionUpgradesOnlyUseMinionProviderStatus(string state, string scan, string expected, string action)
    {
        socket.SessionInfo.McUuid = Guid.NewGuid().ToString("N");
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(socket.SessionInfo.McUuid, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPlan
            {
                ProviderStatus = [new() { Kinds = ["active_task"], State = "pending" }, new() { Kinds = ["minion_setup"], State = state }],
                Scans = scan == null ? [] : [new() { Kind = scan, OnClick = "/is" }]
            });

        await new MinionCommand().Execute(socket, "\"upgrades\"");

        socket.AllParts.Should().Contain(p => p.text.Contains(expected) && p.onClick == action);
    }

    [TestCase("steps upgrade_stat upgrade_stat:scan")]
    [TestCase("focus task_unlock task_unlock:Mine")]
    [TestCase("enable upgrade_modifier")]
    [TestCase("claim Mithril Mining")]
    public async Task PremiumCannotInvokePremiumPlusActionsDirectly(string command)
    {
        Premium();
        await Run(command);
        socket.AllText.Should().Contain("premium plus");
        claims.VerifyNoOtherCalls();
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ClaimUsesExactPublicActiveNameAndCoflnetAccountUntilTierExpiry()
    {
        var expiry = DateTime.UtcNow.AddDays(2);
        tier.Setup(t => t.GetCurrentTierWithExpire(false)).ReturnsAsync((AccountTier.PREMIUM_PLUS, expiry));
        var tasks = new Mock<ITaskApi>();
        tasks.Setup(t => t.TaskPlayerIdResultsGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync([
            new() { Name = "Mithril Mining", Type = TaskType.NUMBER_0, IsAccessible = true, ProfitPerHour = 1000 },
            new() { Name = "Forge", Type = TaskType.NUMBER_1, IsAccessible = true, ProfitPerHour = 1000 },
            new() { Name = "Passive", Type = TaskType.NUMBER_0, MostlyPassive = true, IsAccessible = true, ProfitPerHour = 1000 }
        ]);
        socket.AddService(new TaskService(tasks.Object, NullLogger<TaskService>.Instance));
        claims.Setup(c => c.Claim("1", "Mithril Mining", expiry)).ReturnsAsync(true);
        await Run("claim Mithril");
        await Run("claim Forge");
        await Run("claim Passive");
        claims.VerifyNoOtherCalls();

        await Run("claim mithril mining");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op release");
        // A different linked Minecraft account still uses the original Coflnet reservation.
        socket.SessionInfo.McName = "SecondProfile";
        socket.SessionInfo.McUuid = Guid.NewGuid().ToString("N");
        tasks.Setup(t => t.TaskPlayerIdResultsGetAsync("SecondProfile", 0, It.IsAny<CancellationToken>())).ReturnsAsync([
            new() { Name = "Wheat", Type = TaskType.NUMBER_0, IsAccessible = true, ProfitPerHour = 1000 }
        ]);
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Mithril Mining"] = "1" });
        await Run("claim Wheat");
        claims.Verify(c => c.Claim("1", "Wheat", expiry), Times.Once);
        claims.Verify(c => c.Owners(), Times.Once);
        socket.AllText.Should().Contain("already claimed").And.Contain("Mithril Mining");
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.NONE);
        await Run("release");
        claims.Verify(c => c.Claim("1", "Mithril Mining", expiry), Times.Once);
        claims.Verify(c => c.Release("1"), Times.Once);
        claims.VerifyNoOtherCalls();
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task OtherOwnersMethodIsAbsentFromPlanCachedFallbackStepsAndPin()
    {
        var plan = MiningPlan();
        Guide.Refresher.RememberPlan(plan);
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Mithril Mining"] = "2" });
        var late = new TaskCompletionSource<RecommendationPlan>();
        Guide.PlanFirstAnswerDelay = TimeSpan.FromMilliseconds(1);
        SetupPlans(() => late.Task, () => Task.FromResult(plan));
        await Run("");
        socket.AllText.Should().Contain("Farm wheat").And.NotContain("Mithril").And.NotContain("drill")
            .And.NotContain("Unlock mines").And.NotContain("Scan stats").And.NotContain("Pet for mining");
        late.SetResult(plan);
        await Run("steps active_task active_task:Mithril Mining");
        await Run("focus active_task active_task:Mithril Mining");
        socket.AllText.Should().NotContain("Mithril");
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()), Times.Never);
        plan.ActiveTask.Title.Should().Be("Mine Mithril");
    }

    [Test]
    public async Task ClaimButtonBecomesReleaseForOwnerAndPreservesUpgrades()
    {
        SetupPlans(() => Task.FromResult(MiningPlan()));
        await Run("");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op claim Mithril Mining");
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Mithril Mining"] = "1" });
        await Run("");
        socket.DialogText(1).Should().Contain("[Release]").And.Contain("Buy a drill").And.Contain("Mine Mithril").And.NotContain("[Claim]");
    }

    [Test]
    public async Task NewClaimRemovesPinnedHudAndSlimQueueEntriesWithoutANewRevision()
    {
        var focus = new FocusSnapshot
        {
            Status = "ok", Pinned = true, Revision = 14, Focus = Mining(),
            Queue = [new() { Kind = "active_task", Id = "active_task:Wheat", Title = "Farm wheat" },
                new() { Kind = "active_task", Id = "active_task:Fishing", Title = "Fish" }]
        };
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(focus);
        SetupPlans(() => Task.FromResult(MiningPlan()));
        await Run("on");
        var refresher = Guide.Refresher;
        refresher.LastFocus.Focus.TaskName.Should().Be("Mithril Mining");
        var owners = new Dictionary<string, string> { ["Mithril Mining"] = "2", ["Fishing"] = "3" };
        await refresher.Restrict(GuideAccess.For(socket, owners));
        refresher.LastFocus.Focus.Title.Should().Be("Farm wheat");
        refresher.LastFocus.Pinned.Should().BeFalse();
        refresher.LastFocus.Queue.Should().BeEmpty();
        claims.Setup(c => c.Owners()).ReturnsAsync(owners);
        await Run("steps");
        socket.AllText.Should().Contain("Farm wheat").And.NotContain("Mithril");
        await refresher.RefreshNow();
        refresher.LastFocus.Focus.Title.Should().Be("Farm wheat");
    }

    [Test]
    public async Task ClaimDuringFirstHudReadWinsOverItsStaleOwnerList()
    {
        var pending = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        claims.Setup(c => c.Owners()).Returns(pending.Task);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "ok", Focus = Mining() });
        SetupPlans(() => Task.FromResult(MiningPlan()));

        var draw = Run("on");
        await WaitFor(() => claims.Invocations.Count > 0);
        var restrict = Guide.Refresher.Restrict(GuideAccess.For(socket, new Dictionary<string, string> { ["Mithril Mining"] = "2" }));
        pending.SetResult(new Dictionary<string, string>());
        await Task.WhenAll(draw, restrict);
        Guide.Refresher.LastFocus.Focus.Title.Should().Be("Farm wheat");
    }

    [Test]
    public async Task ClaimDuringChatReadAndReleaseRecheckTheSamePlan()
    {
        var plan = MiningPlan();
        var pending = new TaskCompletionSource<RecommendationPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupPlans(() => pending.Task);
        var read = Run("");
        await WaitFor(() => api.Invocations.Count > 0);
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Mithril Mining"] = "2", ["Wheat"] = "3" });
        pending.SetResult(plan);
        await read;
        socket.AllText.Should().NotContain("Mithril").And.NotContain("wheat");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl task unlocked");
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string>());
        await Run("");
        socket.DialogText(1).Should().Contain("Mine Mithril");
    }

    [Test]
    public async Task PremiumGetsVisibleFocusWhenOldPinWasAnUpgrade()
    {
        Premium();
        var plan = MiningPlan();
        var focus = new FocusSnapshot { Status = "ok", Pinned = true, Focus = plan.Investments[0], Queue = [Mining()] };
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(focus);
        SetupPlans(() => Task.FromResult(plan));
        await Run("on");
        Guide.Refresher.LastFocus.Focus.Kind.Should().Be("active_task");
        await Run("steps");
        socket.AllText.Should().Contain("Go to the mines").And.NotContain("drill");
    }

    [Test]
    public async Task RefinedPlanOffersTaskListWhenAllActiveMethodsAreReserved()
    {
        Guide.PlanRefineDelay = TimeSpan.FromMilliseconds(1);
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Mithril Mining"] = "2", ["Wheat"] = "3" });
        SetupPlans(() => Task.FromResult(PendingPlan()), () => Task.FromResult(MiningPlan()));

        await Run("");
        await WaitFor(() => socket.DialogCount == 2);
        socket.AllText.Should().NotContain("Mithril").And.NotContain("wheat");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl task unlocked");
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
        "disable forge", "enable forge", "focus forge forge:collect", "unpin", "undo forge forge:collect", "derpy minion_collect")] string command)
    {
        socket.SessionInfo.VerifiedMc = false;

        await Run(command);

        api.VerifyNoOtherCalls();
        socket.AllText.Should().Contain("verified");
    }

    [Test]
    public async Task UnverifiedAccountsCannotReadThePlan([Values("", "more forge forge:collect", "settings", "walk forge forge:collect",
        "steps", "steps forge forge:collect")] string command)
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
    public async Task StepsShowsTheCurrentScanProgressAndOnlyLinksUsableTools()
    {
        var scan = new Recommendation
        {
            Type = "scan", Title = "Scan your minions", LiveStatus = "Scan in progress",
            Steps =
            [
                new() { Text = "Travel home", Status = "done", OnClick = "/is" },
                new() { Text = "Open each minion", Status = "doing", Done = 3 },
                new() { Text = "Check your setup", Status = "todo", OnClick = "/cofl minion" },
                new() { Text = "Invalid tool", OnClick = "/is\n/cofl minion" }
            ]
        };
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "ok", Focus = scan });

        await Run("steps");

        socket.AllText.Should().Contain("Scan in progress").And.Contain("Travel home").And.Contain("(3 opened)");
        socket.AllParts.Where(p => p.onClick != null).Select(p => p.onClick).Should().Equal("/cofl minion");
        socket.Executed.Should().BeEmpty();
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()), Times.Once);
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AlternativeTaskStepsAndWalkUseTheFullPlanEvenWhenTheQueueHasAPreview()
    {
        var task = new Recommendation
        {
            Kind = "active_task", Id = "active_task:Mithril Mining", Title = "Mine Mithril",
            StartAsGoal = "/cofl goal add MITHRIL",
            Steps = [new() { Text = "Go to the mines", OnClick = "/warp mines" }]
        };
        var plan = new RecommendationPlan { ActiveTaskAlternatives = [task] };
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Queue = [new() { Kind = task.Kind, Id = task.Id }] });

        await Run("");
        var steps = socket.AllParts.Single(p => p.text.Contains("[Steps]")).onClick;
        steps.Should().Be("/cofl op steps active_task active_task:Mithril Mining");
        await Run(steps["/cofl op ".Length..]);

        socket.AllParts.Should().Contain(p => p.text.Contains("Go to the mines") && p.onClick == "/warp mines");
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()), Times.Never);
        await Run("walk active_task active_task:Mithril Mining");
        socket.Executed.Should().Equal("/cofl goal add MITHRIL");
    }

    [Test]
    public async Task OldModPinShowsTheToolFromThePinResponse()
    {
        socket.SetupVersion("1.0.0");
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot
            {
                Pinned = true, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:start", Title = "Buy a pet", OnClick = "/cofl op buy PET_BEE COMMON" }
            });

        await Run("focus kat kat:start");

        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op buy PET_BEE COMMON");
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()), Times.Never);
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
    public async Task MoreMenuOfAPassiveSlot_ShowsTheFullTimeValueForm()
    {
        var kat = new Recommendation
        {
            Kind = "kat", Id = "kat:start", Title = "Start a Kat pet upgrade",
            Value = new ValueEstimate { OneOffProfit = 6_000_000, RateBasis = "wall_hour", ActiveMinutesMin = 2, ActiveMinutesMax = 4, ActiveMinutes = 3 }
        };
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "ok", Focus = kat });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(new RecommendationPlan());

        await Run("more kat kat:start");

        socket.AllText.Should().Contain("Profit per cycle").And.Contain("2–4 min").And.Contain("per hour of your time")
            .And.Contain("Runs in parallel with your other tasks while Kat works");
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

    [TestCase("/cofl set x")]
    [TestCase("/cofl goal add X\n/cofl goal add Y")]
    public async Task WalkOnlyRunsASingleGoalCommand(string command)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot
            {
                Status = "ok",
                Focus = new Recommendation { Kind = "forge", Id = "forge:collect", Title = "Forge", StartAsGoal = command }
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
    public void PlanViewMarksUpcomingAdviceAndUnverifiedActiveTaskRequirements()
    {
        var at = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var task = Mining();
        task.Requirements = [new() { Label = "Mining 20", Hard = true, Met = null }];
        task.RequiredItems = [new() { Name = "Mithril Drill", Owned = null }, new() { Name = "Miner's Helmet", Owned = true }];
        task.DueAt = at.AddMinutes(3);
        task.ExpiresAt = at.AddMinutes(20);
        task.LiveStatus = "Waiting for your buy order: 64 of 64 Moondew still to fill";
        var plan = new RecommendationPlan
        {
            ActiveTask = task,
            ActiveTaskAlternatives = [new() { Kind = "active_task", Id = "active_task:Wheat", Title = "Farm Wheat",
                RequiredItems = [new() { Name = "Wheat Hoe", Owned = false }] },
                new() { Kind = "active_task", Id = "active_task:Fishing", Title = "Fish",
                    Steps = [new() { Purchase = new() { Amount = 2 } }] }],
            Checklist = [new() { Kind = "bank", Id = "bank:deposit", Title = "Deposit coins", DueAt = at.AddHours(16).AddMinutes(40) },
                new() { Kind = "forge", Id = "forge:collect", Title = "Collect the Forge", DueAt = at.AddMinutes(-1) }]
        };

        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, socket.FormatPrice, now: at).Build();

        parts.Single(p => p.text.Contains("Deposit coins")).text.Should().Contain("Due Dec 5 04:40 UTC");
        parts.Single(p => p.text.Contains("Collect the Forge")).text.Should().NotContain("Due");
        parts.Single(p => p.text.Contains(task.Title)).text.Should().Contain("Waiting for Bazaar order")
            .And.NotContain("12:03").And.Contain("Until Dec 4 12:20 UTC").And.Contain("Progression unverified").And.Contain("Required gear unverified");
        parts.Single(p => p.text.Contains("Farm Wheat")).text.Should().Contain("Upfront cost unknown");
        parts.Single(p => p.text.Contains("Fish")).text.Should().Contain("Upfront cost unknown");
        var steps = OptimizePlanView.BuildSteps(DialogBuilder.New, task).Build();
        steps.Should().ContainSingle(p => p.text.Contains("Check that you have") && p.text.Contains("Mithril Drill") && p.onClick == null);
        steps.Should().NotContain(p => p.text.Contains("Miner's Helmet"));
        task.LiveStatus = "In progress, 2M/h expected";
        OptimizePlanView.BuildSteps(DialogBuilder.New, task).Build().Should().NotContain(p => p.text.Contains("Check that you have"));
    }

    [Test]
    public void RefinedChecklistDistinguishesHiddenAndTruncatedItemsFromWithdrawals()
    {
        var items = Enumerable.Range(1, OptimizePlanView.MaxLinesPerSection)
            .Select(i => new Recommendation { Kind = "forge", Id = $"forge:{i}", Title = $"Forge slot {i}" }).ToList();
        var hidden = new Recommendation { Kind = "kat", Id = "kat:start", Title = "Start a Kat pet upgrade" };
        var initial = new RecommendationPlan { Checklist = [hidden, .. items] };
        var newItem = new Recommendation { Kind = "bank", Id = "bank:deposit", Title = "Deposit coins" };
        var refined = new RecommendationPlan
        {
            Checklist = [newItem, .. items.Skip(1), items[0]],
            Suppressed = [new() { Kind = hidden.Kind, ItemId = hidden.Id, Title = hidden.Title, Reason = "snoozed" }]
        };

        var parts = OptimizePlanView.BuildRefined(DialogBuilder.New, refined, initial, socket.FormatPrice).Build();
        var text = string.Concat(parts.Select(p => p.text));

        text.Should().Contain("Updated checklist").And.Contain(newItem.Title).And.Contain("Showing 10 of 11 checklist items")
            .And.Contain("Hidden (1)").And.NotContain("No longer on your checklist");
        parts.Should().ContainSingle(p => p.text.Contains(hidden.Title));
        parts.Should().Contain(p => p.onClick == "/cofl op undo kat kat:start");
    }

    [Test]
    public void RefinedChecklistDoesNotRepeatWaitingItemsWhenOnlyTheRecheckTimeChanges()
    {
        var at = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        RecommendationPlan WaitingAt(DateTime due) => new()
        {
            Checklist = [new() { Kind = "kat", Id = "kat:start", Title = "Start a Kat pet upgrade", DueAt = due,
                LiveStatus = "Waiting for your buy order: 64 of 64 Moondew still to fill" }]
        };
        var initial = WaitingAt(at.AddMinutes(2));
        var refined = WaitingAt(at.AddMinutes(3));

        var parts = OptimizePlanView.BuildRefined(DialogBuilder.New, refined, initial, socket.FormatPrice, now: at).Build();

        parts.Should().NotContain(p => p.text.Contains("checklist") || p.text.Contains("Kat pet upgrade"));
    }

    [TestCase("failed")]
    [TestCase("timeout")]
    [TestCase("skipped")]
    public void MissingProviderOffersRetryInsteadOfIdle(string state)
    {
        var plan = new RecommendationPlan
        {
            ProviderStatus = [new() { State = state, Kinds = ["forge"], Error = "internal failure" }]
        };
        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, socket.FormatPrice).Build();
        parts.Should().Contain(p => p.onClick == "/cofl op" && p.text.Contains("Retry"));
        string.Concat(parts.Select(p => p.text)).Should().NotContain(GuideDisplayRenderer.IdleText).And.NotContain("internal failure");
    }

    [Test]
    public void DeliberatelyHiddenKindDoesNotReportAnOutage()
    {
        var plan = new RecommendationPlan
        {
            ProviderStatus = [new() { State = "skipped", Kinds = ["forge"] }],
            Suppressed = [new() { Kind = "forge", Title = "Forge", Reason = "disabled" }]
        };
        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, socket.FormatPrice).Build();
        parts.Should().NotContain(p => p.text.Contains("Retry"));
    }

    [Test]
    public void StepsExplainTheRecommendationAndUnverifiedRequirementsBeforeTheBuyStep()
    {
        var item = new Recommendation
        {
            Title = "Mine", Summary = "Equip your mining set first.", Affordable = false,
            Requirements = [new() { Label = "Mining 20", Hard = true, Met = null },
                new() { Label = "Fortune 300", Hard = false, Met = false, CurrentText = "240" },
                new() { Label = "Combat 5", Met = true }],
            Steps = [new() { Text = "Buy a pickaxe", OnClick = "/ahs pickaxe" }]
        };
        var parts = OptimizePlanView.BuildSteps(DialogBuilder.New, item).Build();
        var text = string.Concat(parts.Select(p => p.text));
        text.Should().Contain(item.Summary).And.Contain("purse").And.Contain("Mining 20").And.Contain("unverified")
            .And.Contain("Recommended").And.Contain("240").And.NotContain("Combat 5");
        text.IndexOf("Mining 20").Should().BeLessThan(text.IndexOf("Buy a pickaxe"));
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

    [TestCase(true, "ok", "forge:other")]
    [TestCase(false, "ok", "forge:collect")]
    [TestCase(true, "unavailable", null)]
    public async Task PinDoesNotConfirmAnUnavailableOrDifferentFocus(bool pinned, string status, string id)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Pinned = pinned, Status = status, Focus = id == null ? null : new() { Kind = "forge", Id = id } });

        await Run("focus forge forge:collect");

        socket.AllText.Should().NotContain("Focused on");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op steps");
    }

    [Test]
    public async Task APinWithoutAResponseOffersAReadInsteadOfClaimingSuccess()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusPutAsync(Player, It.IsAny<FocusPin>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FocusSnapshot)null);

        await Run("focus forge forge:collect");

        socket.AllText.Should().NotContain("Focused on");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op steps");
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

        socket.AllText.Should().Contain("Close").And.Contain("Nothing is hidden").And.Contain("plan is unavailable").And.NotContain(GuideDisplayRenderer.IdleText);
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

    [TestCase("active_task", "active_task:Piscary Fishing (Hunting)")]
    [TestCase("active_task", "active_task:Defend Jerry's Workshop")]
    [TestCase("minion_setup", "minion_setup:replace:COAL_GENERATOR_5#1")]
    [TestCase("minion_setup", "minion_setup:replace:-12,65,4")]
    [TestCase("upgrade_modifier", "upgrade_modifier:Mithril Mining:reforge:->auspicious|gem:rough>fine")]
    public void PlanLinksKeepTheFullProviderItemId(string kind, string id)
    {
        var plan = new RecommendationPlan { Investments = [new() { Kind = kind, Id = id, Title = "Upgrade" }] };
        var links = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, d => d.ToString()).Build().Select(p => p.onClick);
        links.Should().Contain(new[] { $"/cofl op focus {kind} {id}", $"/cofl op steps {kind} {id}" });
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

    private static RecommendationPlan PlanOf(string title)
        => new() { Checklist = new() { new Recommendation { Kind = "kat", Id = "kat:collect", Title = title } } };

    private async Task WarmSessionWith(FocusSnapshot focus, RecommendationPlan plan)
    {
        InstallGuide(GuideChoice.On);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(focus);
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        socket.SessionInfo.Guide!.PlanFirstAnswerDelay = TimeSpan.FromMilliseconds(50);
        GuideSession.NotifyActivity(socket, new ChatBatchCommand());
        await socket.SessionInfo.Guide.EnsureChoiceLoaded();
        await socket.SessionInfo.Guide.Refresher.Idle;
    }

    private static async Task WaitForDialog(CommandSocket target, string text)
    {
        for (var i = 0; i < 300 && !target.AllText.Contains(text); i++)
            await Task.Delay(10);
        target.AllText.Should().Contain(text);
    }

    [Test]
    public async Task ASlowPlanReadIsAnsweredFromTheLastKnownPlanAndFollowedByTheFullView()
    {
        await WarmSessionWith(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Old plan entry" } },
            PlanOf("Old plan entry"));
        var slowPlan = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).Returns(slowPlan.Task);

        await Run("");

        socket.AllText.Should().Contain("Old plan entry").And.Contain(OptimizePlanView.RefreshingText);
        slowPlan.SetResult(PlanOf("Fresh plan entry"));
        await WaitForDialog(socket, "Fresh plan entry");
    }

    private static readonly FocusSnapshot OldFocus = new() { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Old plan entry" } };

    private int ViewCount() => socket.AllText.Split("What to do next").Length - 1;

    private async Task<TaskCompletionSource<RecommendationPlan>> SlowPlanAfterWarmup(RecommendationPlan known)
    {
        await WarmSessionWith(OldFocus, known);
        var slow = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).Returns(slow.Task);
        return slow;
    }

    [Test]
    public async Task AFollowUpIdenticalToTheFallbackIsNotSentAgain()
    {
        var slow = await SlowPlanAfterWarmup(PlanOf("Old plan entry"));

        await Run("");
        slow.SetResult(PlanOf("Old plan entry"));
        await Task.Delay(300);

        ViewCount().Should().Be(1);
    }

    [Test]
    public async Task AFollowUpThatDiffersFromTheFallbackIsSent()
    {
        var slow = await SlowPlanAfterWarmup(PlanOf("Old plan entry"));

        await Run("");
        slow.SetResult(PlanOf("Fresh plan entry"));
        await WaitForDialog(socket, "Fresh plan entry");

        ViewCount().Should().Be(2);
    }

    [Test]
    public async Task ANullPlanWithinTheDelayIsAnAnswerWithoutFallbackOrFollowUp()
    {
        await WarmSessionWith(OldFocus, PlanOf("Old plan entry"));
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync((RecommendationPlan?)null);

        await Run("");
        await Task.Delay(300);

        ViewCount().Should().Be(1);
        socket.AllText.Should().NotContain(OptimizePlanView.RefreshingText).And.NotContain("Old plan entry");
    }

    [Test]
    public async Task ALateReadFailureTellsTheUserWhileTheKnownPlanStaysShown()
    {
        var slow = await SlowPlanAfterWarmup(PlanOf("Old plan entry"));

        await Run("");
        slow.SetException(new InvalidOperationException("down"));
        await WaitForDialogOrMessage("Could not refresh your plan");

        socket.AllText.Should().Contain("Old plan entry").And.Contain(OptimizePlanView.RefreshingText);
    }

    [Test]
    public async Task AReadThatFailsWithinTheDelayShowsTheKnownPlanInsteadOfTheError()
    {
        await WarmSessionWith(OldFocus, PlanOf("Old plan entry"));
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        Func<Task> run = () => Run("");

        await run.Should().NotThrowAsync();
        socket.AllText.Should().Contain("Old plan entry").And.Contain(OptimizePlanView.RefreshingText);
        socket.AllText.Should().NotContain("not available");
    }

    [Test]
    public async Task NothingIsSentWhenTheSocketClosedDuringTheLateRead()
    {
        var slow = await SlowPlanAfterWarmup(PlanOf("Old plan entry"));
        await Run("");

        socket.Closed = true;
        slow.SetResult(PlanOf("Fresh plan entry"));
        await Task.Delay(300);

        socket.AllText.Should().NotContain("Fresh plan entry");
    }

    [Test]
    public async Task NoFailureMessageIsSentWhenTheSocketClosedDuringTheLateRead()
    {
        var slow = await SlowPlanAfterWarmup(PlanOf("Old plan entry"));
        await Run("");

        socket.Closed = true;
        slow.SetException(new InvalidOperationException("down"));
        await Task.Delay(300);

        socket.AllText.Should().NotContain("Could not refresh");
    }

    [Test]
    public async Task APlanOlderThanTenMinutesIsNotShownAsTheAnswerOfASlowRead()
    {
        var offset = TimeSpan.Zero;
        InstallGuide(GuideChoice.On, () => DateTime.UtcNow + offset);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Focus entry" } });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(PlanOf("Stale plan entry"));
        socket.SessionInfo.Guide!.PlanFirstAnswerDelay = TimeSpan.FromMilliseconds(50);
        GuideSession.NotifyActivity(socket, new ChatBatchCommand());
        await socket.SessionInfo.Guide.EnsureChoiceLoaded();
        await socket.SessionInfo.Guide.Refresher.Idle;
        offset = TimeSpan.FromMinutes(11);
        var slow = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).Returns(slow.Task);

        await Run("");

        socket.AllText.Should().Contain("Focus entry").And.NotContain("Stale plan entry");
        slow.SetResult(PlanOf("Fresh plan entry"));
        await WaitForDialog(socket, "Fresh plan entry");
    }

    [Test]
    public async Task APlanReadByTheCommandBecomesTheKnownPlan()
    {
        await WarmSessionWith(OldFocus, PlanOf("Old plan entry"));
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(PlanOf("Fast entry"));
        await Run("");
        var slow = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).Returns(slow.Task);

        await Run("");

        socket.AllText.Split(OptimizePlanView.RefreshingText).Length.Should().Be(2);
        socket.DialogText(socket.DialogCount - 1).Should().Contain("Fast entry");
        slow.SetResult(PlanOf("Fast entry"));
    }

    [Test]
    public void DefaultOffEntriesOfferEnableInsteadOfUndo()
    {
        var plan = new RecommendationPlan
        {
            Suppressed = new() { new SuppressedRecommendation { Kind = "risky_picks", ItemId = "", Title = "Low-margin or volatile picks", Reason = "default_off" } }
        };

        var parts = OptimizePlanView.BuildPlan(DialogBuilder.New, plan, socket.FormatPrice).Build();

        parts.Should().Contain(p => p.text.Contains("[Enable]") && p.hover.Contains("Turn this on") && p.onClick.ToString() == "/cofl op enable risky_picks");
        parts.Should().NotContain(p => p.text.Contains("[Undo]"));
    }

    [Test]
    public async Task EnablingADefaultOffKindSaysNowSuggesting()
    {
        await WarmSessionWith(OldFocus, new RecommendationPlan
        {
            Suppressed = new() { new SuppressedRecommendation { Kind = "risky_picks", ItemId = "", Title = "Risky", Reason = "default_off" } }
        });
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindPutAsync(Player, "risky_picks", It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences());

        await Run("enable risky_picks");

        socket.AllText.Should().Contain("Now suggesting").And.NotContain("again");
    }

    private async Task WaitForDialogOrMessage(string text)
    {
        for (var i = 0; i < 300 && !socket.AllText.Contains(text); i++)
            await Task.Delay(10);
        socket.AllText.Should().Contain(text);
    }

    [Test]
    public async Task ASlowPlanReadFallsBackToTheLastFocusWhenNoPlanIsKnown()
    {
        InstallGuide(GuideChoice.On);
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Focus entry" } });
        var slowPlan = new TaskCompletionSource<RecommendationPlan>();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).Returns(slowPlan.Task);
        socket.SessionInfo.Guide!.PlanFirstAnswerDelay = TimeSpan.FromMilliseconds(50);
        GuideSession.NotifyActivity(socket, new ChatBatchCommand());
        await socket.SessionInfo.Guide.EnsureChoiceLoaded();
        for (var i = 0; i < 300 && socket.SessionInfo.Guide.Refresher.LastFocus == null; i++)
            await Task.Delay(10);

        await Run("");

        socket.AllText.Should().Contain("Focus entry").And.Contain(OptimizePlanView.RefreshingText);
        slowPlan.SetResult(PlanOf("Fresh plan entry"));
        await WaitForDialog(socket, "Fresh plan entry");
    }

    [Test]
    public async Task AFastPlanReadIsShownWithoutTheRefreshingMarker()
    {
        await WarmSessionWith(new FocusSnapshot { Revision = 1, Status = "ok", Focus = new Recommendation { Kind = "kat", Id = "kat:collect", Title = "Old" } },
            PlanOf("Old"));
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(PlanOf("Fast entry"));

        await Run("");

        socket.AllText.Should().Contain("Fast entry").And.NotContain(OptimizePlanView.RefreshingText);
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
        var refined = new RecommendationPlan
        {
            ActiveTask = new Recommendation { Kind = "active_task", Id = "active_task:Mithril", Title = "Mine Mithril" },
            ActiveTaskAlternatives = [new() { Kind = "active_task", Id = "active_task:Wheat", Title = "Farm Wheat" }]
        };
        var initial = PendingPlan();
        initial.Checklist.Add(new() { Kind = "kat", Id = "kat:start", Title = "Start a Kat pet upgrade" });
        initial.Checklist.Add(new() { Kind = "bank", Id = "bank:deposit", Title = "Deposit 1M coins" });
        refined.Checklist = [initial.Checklist[0], new() { Kind = "bank", Id = "bank:deposit", Title = "Deposit 2M coins" },
            new() { Kind = "forge", Id = "forge:collect", Title = "Collect the Forge" }];
        initial.Scans = [new() { Kind = "minion", Id = "minion:scan", Title = "Check your minions" }];
        refined.Scans = [initial.Scans[0], new() { Kind = "upgrade_stat", Id = "upgrade_stat:scan", Title = "Open your stats" }];
        refined.Suppressed = [new() { Kind = "active_task", ItemId = "active_task:Fish", Title = "Fish", Reason = "snoozed" }];
        SetupPlans(() => Task.FromResult(initial), () => Task.FromResult(refined));

        await Run("");

        var first = socket.DialogText(0);
        first.Should().Contain("Kat is done").And.Contain("Start a Kat pet upgrade").And.Contain("Deposit 1M coins")
            .And.Contain(OptimizePlanView.CalculatingText);
        await WaitFor(() => socket.DialogCount == 2);
        socket.DialogText(1).Should().Contain("Open your stats").And.NotContain("Check your minions");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op undo active_task active_task:Fish");
        socket.DialogText(1).Should().Contain("Mine Mithril").And.Contain("Other active tasks").And.Contain("Farm Wheat");
        socket.DialogText(1).Should().Contain("Updated checklist").And.Contain("Deposit 2M coins").And.Contain("Collect the Forge")
            .And.Contain("No longer on your checklist: §fStart a Kat pet upgrade").And.NotContain("Deposit 1M coins");
        socket.AllParts.Should().ContainSingle(p => p.onClick == "/cofl op focus kat kat:start");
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

    private const string GoneLine = "There was an error with the auction house! (AUCTION_EXPIRED_OR_NOT_FOUND)";
    private Mock<IPetAuctionSource> auctions = null!;
    private Mock<ISellerHints> hints = null!;

    private static List<AuctionCandidate> Candidates(int count)
        => Enumerable.Range(1, count).Select(i => new AuctionCandidate($"uuid{i}", $"seller{i}", i * 1000)).ToList();

    /// <summary>Realistic delay of hypixel's reply: 500 ms chat batching plus round trips.</summary>
    private static readonly TimeSpan Reply = TimeSpan.FromMilliseconds(800);
    private DateTime now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    private void SetupBuy(int candidates = 3)
    {
        auctions = new Mock<IPetAuctionSource>();
        auctions.Setup(a => a.Cheapest("PET_BEE", Tier.COMMON, It.IsAny<string>(), 5, It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(Candidates(candidates));
        socket.SessionInfo.AuctionWatch = new AuctionOpenWatch(() => now);
        hints = new Mock<ISellerHints>();
        socket.AddService(auctions.Object);
        socket.AddService(hints.Object);
    }

    private Task Chat(params string[] lines)
        => new ChatBatchCommand().Execute(socket, Newtonsoft.Json.JsonConvert.SerializeObject(lines));

    [Test]
    public async Task Buy_OpensTheCheapestAuctionWithViewauction()
    {
        SetupBuy();

        await Run("buy PET_BEE COMMON");

        socket.Executed.Should().Equal("/viewauction uuid1");
        auctions.Verify(a => a.Cheapest("PET_BEE", Tier.COMMON, It.IsAny<string>(), OptimizeActions.MaxCandidates, It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        choiceStore.Saves.Should().Be(0, "buying from the display does not change the opt in");
    }

    [Test]
    public async Task Buy_AuctionGone_OpensTheNextCandidateAndHintsSkyProxy()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");

        now += Reply;

        await Chat("There was an error with the auction house!");

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        hints.Verify(h => h.Hint("seller1"), Times.Once);
        socket.AllText.Should().Contain("That auction is gone, opening the next cheapest");
    }

    [Test]
    public async Task Buy_ErrorLineAmongOtherLinesWithColorCode_Counts()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");

        now += Reply;

        await Chat("Something else", "§c" + GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
    }

    [Test]
    public async Task Buy_AllCandidatesGone_SaysSoAndSuggestsRunningItAgain()
    {
        SetupBuy(2);
        await Run("buy PET_BEE COMMON");

        now += Reply;
        await Chat(GoneLine);
        now += Reply;
        await Chat(GoneLine);
        now += Reply;
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        socket.AllText.Should().Contain("All 2 cheapest auctions are gone").And.Contain("/cofl op buy PET_BEE COMMON");
        hints.Verify(h => h.Hint(It.IsAny<string>()), Times.Exactly(2));
    }

    [Test]
    public async Task Buy_ErrorAfterTheWindow_IsIgnored()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += AuctionOpenWatch.Window + TimeSpan.FromSeconds(1);

        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1");
        hints.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Buy_APurchaseEndsTheFlow()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");

        await Chat("You purchased Bee for 1,000 coins!");
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1");
        hints.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ErrorLineWithoutAFlow_DoesNothing()
    {
        SetupBuy();
        socket.SessionInfo.AuctionWatch = null;

        await Chat(GoneLine);

        socket.Executed.Should().BeEmpty();
        hints.VerifyNoOtherCalls();
        socket.SessionInfo.AuctionWatch.Should().BeNull("sessions without a flow carry no state");
    }

    [Test]
    public async Task OpenedFlipAuction_GoneError_HintsTheSellerOnly()
    {
        SetupBuy();
        socket.SessionInfo.AuctionWatch = new AuctionOpenWatch();
        socket.SessionInfo.AuctionWatch.Opened("flipseller");

        await Chat(GoneLine);

        hints.Verify(h => h.Hint("flipseller"), Times.Once);
        socket.Executed.Should().BeEmpty();
        socket.AllText.Should().NotContain("All ");
    }

    [Test]
    public async Task Buy_NoAuctionFound_SaysSoWithoutOpeningAnything()
    {
        SetupBuy(0);

        await Run("buy PET_BEE COMMON");

        socket.Executed.Should().BeEmpty();
        socket.AllText.Should().Contain("No active auction found");
    }

    [TestCase("buy")]
    [TestCase("buy PET_BEE")]
    [TestCase("buy PET_BEE NOTATIER")]
    [TestCase("buy PET_BEE;/x COMMON")]
    public async Task Buy_WithBadArguments_ShowsUsageAndLooksNothingUp(string args)
    {
        SetupBuy();

        await Run(args);

        socket.AllText.Should().Contain("Use /cofl op buy");
        auctions.VerifyNoOtherCalls();
        socket.Executed.Should().BeEmpty();
    }

    [Test]
    public async Task Buy_BelowPremium_GetsThePurchasePromptAndNoAuction()
    {
        SetupBuy();
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.STARTER_PREMIUM);

        await Run("buy PET_BEE COMMON");

        socket.AllText.Should().Contain("premium user");
        auctions.VerifyNoOtherCalls();
        socket.Executed.Should().BeEmpty();
    }

    [Test]
    public async Task Buy_FirstOpenOffersANextButton()
    {
        SetupBuy();

        await Run("buy PET_BEE COMMON");

        socket.AllParts.Should().Contain(p => p.onClick == AuctionOpenWatch.NextCommand);
    }

    [Test]
    public async Task Buy_TwoErrorBatchesWithinTheGuard_OpenOnlyTheSecondCandidate()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += Reply;
        await Chat(GoneLine);

        now += TimeSpan.FromMilliseconds(100);
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        hints.Verify(h => h.Hint("seller1"), Times.Once);
        hints.Verify(h => h.Hint("seller2"), Times.Never);
    }

    [Test]
    public async Task Buy_ErrorAfterTheGuard_OpensTheThirdCandidate()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += Reply;
        await Chat(GoneLine);

        now += Reply;
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2", "/viewauction uuid3");
        hints.Verify(h => h.Hint("seller2"), Times.Once);
    }

    [Test]
    public async Task Buy_ManualNext_OpensTheNextWithoutHinting()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += TimeSpan.FromMilliseconds(600);

        await Run("buy next");

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        hints.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Buy_ManualNextTwiceWithin500Ms_OpensOnlyOnce()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += TimeSpan.FromMilliseconds(600);

        await Run("buy next");
        now += TimeSpan.FromMilliseconds(100);
        await Run("buy next");

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        socket.AllText.Should().NotContain("no other auction", "a double click is not an error");
    }

    [Test]
    public async Task Buy_FirstErrorLandingAt800Ms_IsNotSwallowedByAGuard()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += Reply;

        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid2");
        hints.Verify(h => h.Hint("seller1"), Times.Once);
    }

    [Test]
    public async Task Buy_ErrorWithinTheAdvanceGuard_IsIgnoredButALaterOneAdvances()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += Reply;
        await Chat(GoneLine);

        now += TimeSpan.FromMilliseconds(300);
        await Chat(GoneLine);
        socket.Executed.Should().HaveCount(2);

        now += TimeSpan.FromMilliseconds(200);
        await Chat(GoneLine);
        socket.Executed.Should().HaveCount(3);
    }

    [Test]
    public async Task Buy_ManualNextWithoutAFlowOrAtTheEnd_SaysSo()
    {
        SetupBuy(1);
        await Run("buy next");
        await Run("buy PET_BEE COMMON");
        now += TimeSpan.FromMilliseconds(600);
        await Run("buy next");

        socket.Executed.Should().Equal("/viewauction uuid1");
        socket.AllText.Should().Contain("no other auction").And.NotContain("Use /cofl op buy <");
    }

    [Test]
    public async Task Buy_DoubleStartWithinTheGuard_OpensOnce()
    {
        SetupBuy();

        await Run("buy PET_BEE COMMON");
        await Run("buy PET_BEE COMMON");

        socket.Executed.Should().Equal("/viewauction uuid1");
    }

    [Test]
    public async Task Buy_RunAgainAfterTheDedupeWindow_StartsOver()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += AuctionOpenWatch.StartDedupe + TimeSpan.FromMilliseconds(100);

        await Run("buy PET_BEE COMMON");

        socket.Executed.Should().Equal("/viewauction uuid1", "/viewauction uuid1");
    }

    [Test]
    public async Task Buy_ColoredPurchaseLine_EndsTheFlow()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");

        await Chat("§aYou purchased Bee for 1,000 coins!");
        now += Reply;
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid1");
    }

    [Test]
    public async Task Buy_AFailingSocketSend_DoesNotStopTheRestOfTheBatch()
    {
        SetupBuy();
        await Run("buy PET_BEE COMMON");
        now += Reply;
        socket.ThrowOnExecute = true;

        await Chat(GoneLine, "Profile ID: abc-123");

        socket.SessionInfo.ProfileId.Should().Be("abc-123");
    }

    [Test]
    public async Task Buy_LookupFailure_SaysSoInsteadOfNoAuctionFound()
    {
        SetupBuy();
        auctions.Setup(a => a.Cheapest(It.IsAny<string>(), It.IsAny<Tier>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        await Run("buy PET_BEE COMMON");

        socket.AllText.Should().Contain("Couldn't look up auctions").And.NotContain("No active auction found");
        socket.Executed.Should().BeEmpty();
    }

    [Test]
    public async Task Buy_RunAgainAfterExhaustion_ExcludesTheAuctionsKnownToBeGone()
    {
        SetupBuy(2);
        await Run("buy PET_BEE COMMON");
        now += Reply;
        await Chat(GoneLine);
        now += Reply;
        await Chat(GoneLine);
        now += TimeSpan.FromSeconds(1);

        await Run("buy PET_BEE COMMON");

        auctions.Verify(a => a.Cheapest("PET_BEE", Tier.COMMON, It.IsAny<string>(), 5,
            It.Is<IReadOnlyCollection<string>>(g => g.Count == 2 && g.Contains("uuid1") && g.Contains("uuid2"))), Times.Once);
    }

    private const string Exact = "0123456789abcdef0123456789abcdef";

    [Test]
    public async Task Buy_WithAuctionUuid_OpensThatAuctionFirstThenTheCheapest()
    {
        SetupBuy();
        auctions.Setup(a => a.FindActive(Exact, "PET_BEE", Tier.COMMON, It.IsAny<string>()))
            .ReturnsAsync(new AuctionCandidate(Exact, "sellerX", 9000));

        await Run($"buy PET_BEE COMMON {Exact}");
        now += Reply;
        await Chat(GoneLine);
        now += Reply;
        await Chat(GoneLine);

        socket.Executed.Should().Equal($"/viewauction {Exact}", "/viewauction uuid1", "/viewauction uuid2");
    }

    [Test]
    public async Task Buy_WithDashedUuid_LooksUpTheUndashedForm()
    {
        SetupBuy();

        await Run("buy PET_BEE COMMON 01234567-89ab-cdef-0123-456789abcdef");

        auctions.Verify(a => a.FindActive(Exact, "PET_BEE", Tier.COMMON, It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task Buy_ExactAuctionAlsoAmongTheCheapest_IsNotListedTwice()
    {
        SetupBuy();
        auctions.Setup(a => a.FindActive(Exact, "PET_BEE", Tier.COMMON, It.IsAny<string>()))
            .ReturnsAsync(new AuctionCandidate("uuid2", "seller2", 2000));

        await Run($"buy PET_BEE COMMON {Exact}");
        now += Reply;
        await Chat(GoneLine);
        now += Reply;
        await Chat(GoneLine);

        socket.Executed.Should().Equal("/viewauction uuid2", "/viewauction uuid1", "/viewauction uuid3");
    }

    [Test]
    public async Task Buy_ExactAuctionNoLongerMatches_UsesTheCheapest()
    {
        SetupBuy();
        auctions.Setup(a => a.FindActive(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Tier>(), It.IsAny<string>()))
            .ReturnsAsync((AuctionCandidate)null!);

        await Run($"buy PET_BEE COMMON {Exact}");

        socket.Executed.Should().Equal("/viewauction uuid1");
    }

    [Test]
    public async Task Buy_ExactLookupFails_UsesTheCheapest()
    {
        SetupBuy();
        auctions.Setup(a => a.FindActive(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Tier>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        await Run($"buy PET_BEE COMMON {Exact}");

        socket.Executed.Should().Equal("/viewauction uuid1");
    }

    [Test]
    public async Task Buy_ExactAuctionKnownGone_IsNotLookedUpAgain()
    {
        SetupBuy(1);
        auctions.Setup(a => a.FindActive(Exact, "PET_BEE", Tier.COMMON, It.IsAny<string>()))
            .ReturnsAsync(new AuctionCandidate(Exact, "sellerX", 9000));
        await Run($"buy PET_BEE COMMON {Exact}");
        now += Reply;
        await Chat(GoneLine);
        now += TimeSpan.FromSeconds(2);

        await Run($"buy PET_BEE COMMON {Exact}");

        auctions.Verify(a => a.FindActive(Exact, It.IsAny<string>(), It.IsAny<Tier>(), It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task Buy_InvalidUuidToken_ShowsUsage()
    {
        SetupBuy();

        await Run("buy PET_BEE COMMON not-a-uuid");

        socket.AllText.Should().Contain("Use /cofl op buy");
        socket.Executed.Should().BeEmpty();
    }

    [Test]
    public async Task Buy_CheapestLookupFailsButExactIsKnown_StillOpensTheExactAuction()
    {
        SetupBuy();
        auctions.Setup(a => a.FindActive(Exact, "PET_BEE", Tier.COMMON, It.IsAny<string>()))
            .ReturnsAsync(new AuctionCandidate(Exact, "sellerX", 9000));
        auctions.Setup(a => a.Cheapest(It.IsAny<string>(), It.IsAny<Tier>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        await Run($"buy PET_BEE COMMON {Exact}");

        socket.Executed.Should().Equal($"/viewauction {Exact}");
        socket.AllText.Should().NotContain("Couldn't look up auctions");
    }

    private const string DerpyItem = "minion_collect:until_derpy";

    private void SetupDerpyWrite(RecommendationPreferences answer, Action<RecommendationPreferenceUpdate> capture = null)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(Player, "minion_collect", DerpyItem,
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .Callback<string, string, string, RecommendationPreferenceUpdate, int, CancellationToken>((_, _, _, body, _, _) => capture?.Invoke(body))
            .ReturnsAsync(answer);
    }

    [Test]
    public async Task DerpyWaitsUntilDerpyAndOffersAnUndo()
    {
        RecommendationPreferenceUpdate body = null;
        var until = new DateTime(2027, 1, 11, 7, 15, 0, DateTimeKind.Utc);
        SetupDerpyWrite(new RecommendationPreferences
        {
            Entries = new() { new RecommendationPreference("minion_collect", DerpyItem, false, until, DateTime.UtcNow) }
        }, b => body = b);

        await Run("derpy minion_collect");

        body.Until.Should().Be("derpy");
        body.SnoozeMinutes.Should().BeNull();
        socket.AllText.Should().Contain("Waiting for Derpy (takes office Jan 11 07:15 UTC if elected)").And.Contain("how much to take");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op undo minion_collect minion_collect:until_derpy");
    }

    [Test]
    public async Task DerpyWithoutADateStillConfirms()
    {
        SetupDerpyWrite(new RecommendationPreferences());

        await Run("derpy minion_collect");

        socket.AllText.Should().Contain("Waiting for Derpy.").And.NotContain("takes office");
    }

    [Test]
    public async Task DerpyWithoutAScheduledTermSaysSo()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(Player, "minion_collect", DerpyItem,
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(409, "no term"));

        await Run("derpy minion_collect");

        socket.AllText.Should().Contain("No Derpy term is scheduled right now");
        socket.AllParts.Should().NotContain(p => p.onClick != null && p.onClick.Contains("undo"));
    }

    [Test]
    public async Task DerpyOnlyAppliesToMinionCollecting()
    {
        await Run("derpy forge");

        socket.AllText.Should().Contain("Only minion collecting");
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task DerpyNeedsPremium()
    {
        tier.Setup(t => t.GetCurrentCached()).ReturnsAsync(AccountTier.STARTER_PREMIUM);

        await Run("derpy minion_collect");

        socket.AllText.Should().Contain("premium user");
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task MoreMenuOffersUntilDerpyOnlyWithTheAction()
    {
        var focus = new Recommendation
        {
            Kind = "minion_collect", Id = "minion_collect:all", Title = "Collect minions",
            Actions = new() { new RecommendationAction("until_derpy", "Until Derpy", "hover") }
        };
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Status = "ok", Focus = focus });
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Player, 0, It.IsAny<CancellationToken>())).ReturnsAsync(new RecommendationPlan());

        await Run("more minion_collect minion_collect:all");
        focus.Actions = null;
        await Run("more minion_collect minion_collect:all");

        socket.AllParts.Count(p => p.onClick == "/cofl op derpy minion_collect").Should().Be(1);
    }

    [Test]
    public async Task SettingsShowTheDerpyWaitWithItsDate()
    {
        var until = new DateTime(2027, 1, 11, 7, 15, 0, DateTimeKind.Utc);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesGetAsync(Player, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences
            {
                Entries = new() { new RecommendationPreference("minion_collect", DerpyItem, false, until, DateTime.UtcNow) }
            });

        await Run("settings");

        socket.AllText.Should().Contain("Waiting for Derpy until Jan 11");
        socket.AllParts.Should().Contain(p => p.onClick == "/cofl op undo minion_collect minion_collect:until_derpy");
    }

    [Test]
    public async Task DerpyAcceptsTheKindInAnyCase()
    {
        SetupDerpyWrite(new RecommendationPreferences());

        await Run("derpy Minion_Collect");

        socket.AllText.Should().Contain("Waiting for Derpy").And.NotContain("Only minion collecting");
    }

    [Test]
    public void HiddenEntriesFormatTheirDateWithEnglishMonthsInAnyCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var plan = new RecommendationPlan
            {
                Suppressed = new() { new SuppressedRecommendation { Kind = "kat", ItemId = "kat:x", Title = "Kat", Reason = "snoozed", SnoozedUntil = new DateTime(2027, 3, 11, 7, 15, 0, DateTimeKind.Utc) } }
            };

            var text = string.Concat(OptimizePlanView.BuildPlan(DialogBuilder.New, plan, d => d.ToString()).Build().Select(p => p.text));

            text.Should().Contain("until Mar 11 07:15 UTC");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }
}
