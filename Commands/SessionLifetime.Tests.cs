using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Filter;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using static Coflnet.Sky.ModCommands.Tests.ModSessionLifesycleTests;

namespace Coflnet.Sky.ModCommands.Tests;

/// <summary>
/// A disposed session must not keep looping, subscribing or registering anything
/// </summary>
[NonParallelizable]
public class SessionLifetimeTests
{
    private const string StringId = "AAECAwQFBgcICQoLDA0ODw==";
    private bool devModeBefore;
    private TestSocket socket;
    private ExposedLifecycle lifesycle;

    [SetUp]
    public void Setup()
    {
        devModeBefore = MinecraftSocket.IsDevMode;
        MinecraftSocket.IsDevMode = false;
        DiHandler.ResetProvider();
        var flipTracking = Mock.Of<IFlipTrackingService>();
        var isSold = Mock.Of<IIsSold>();
        DiHandler.OverrideService<IIsSold, IIsSold>(isSold);
        DiHandler.OverrideService<IDelayExemptList, IDelayExemptList>(new DelayExemptionList());
        DiHandler.OverrideService<IFlipTrackingService, IFlipTrackingService>(flipTracking);
        DiHandler.OverrideService<IFlipReceiveTracker, IFlipTrackingService>(flipTracking);
        DiHandler.OverrideService<FilterEngine, FilterEngine>(new FilterEngine(Mock.Of<INBT>()));
        DiHandler.OverrideService<FlipperService, FlipperService>(new FlipperService(null, NullLogger<FlipperService>.Instance));
        socket = new TestSocket();
        lifesycle = new ExposedLifecycle(socket);
        socket.SetLifecycle(lifesycle);
        lifesycle.UserId = SelfUpdatingValue<string>.CreateNoUpdate((string)null);
    }

    [TearDown]
    public void Restore() => MinecraftSocket.IsDevMode = devModeBefore;

    [Test]
    public async Task LoginPromptStopsAfterOneHour()
    {
        var delays = new List<TimeSpan>();
        lifesycle.LoginPromptDelay = (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        };

        await lifesycle.RunLoginPromptLoop(StringId).WaitAsync(TimeSpan.FromSeconds(5));

        delays.Should().NotBeEmpty();
        delays.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().Be(TimeSpan.FromHours(1));
    }

    [Test]
    public async Task LoginPromptStopsWhenSessionIsDisposed()
    {
        lifesycle.LoginPromptDelay = (delay, token) => Task.Delay(Timeout.Infinite, token);
        var loop = lifesycle.RunLoginPromptLoop(StringId);
        loop.IsCompleted.Should().BeFalse();

        lifesycle.Dispose();

        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        lifesycle.SessionToken.IsCancellationRequested.Should().BeTrue();
    }

    [Test]
    public async Task LoginPromptStopsWhenUserLogsIn()
    {
        var calls = 0;
        lifesycle.LoginPromptDelay = async (delay, _) =>
        {
            calls++;
            await lifesycle.UserId.Update("5");
        };

        await lifesycle.RunLoginPromptLoop(StringId).WaitAsync(TimeSpan.FromSeconds(5));

        calls.Should().Be(1);
    }

    [Test]
    public async Task LoginPromptStopsAfterNoLogin()
    {
        var calls = 0;
        lifesycle.LoginPromptDelay = (delay, _) =>
        {
            calls++;
            lifesycle.StopLoginPrompts();
            return Task.CompletedTask;
        };

        await lifesycle.RunLoginPromptLoop(StringId).WaitAsync(TimeSpan.FromSeconds(5));

        calls.Should().Be(1);
        socket.Messages.SelectMany(m => m).Should().NotContain(p => p.text.Contains("to stop receiving this"));
    }

    [Test]
    public async Task SetupAfterDisposeCreatesNothing()
    {
        lifesycle.Dispose();

        await lifesycle.SetupConnectionSettings(StringId);

        lifesycle.PingTimer.Should().BeNull();
        lifesycle.TierManager.Should().BeNull();
    }

    [Test]
    public async Task LoginOriginStaysRecordedLongAfterConnecting()
    {
        OverrideEmptySettings();
        var now = TimeSpan.Zero;
        var recordedAt = new List<TimeSpan>();
        var waited = new TaskCompletionSource();
        lifesycle.OnRecordLoginOrigin = () => recordedAt.Add(now);
        lifesycle.LoginPromptDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        lifesycle.LoginOriginDelay = (delay, token) =>
        {
            if (now >= TimeSpan.FromHours(4))
            {
                waited.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
            now += delay;
            return Task.CompletedTask;
        };

        var setup = lifesycle.SetupConnectionSettings(StringId);
        await waited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifesycle.Dispose();
        await IgnoreFailure(setup);

        recordedAt[0].Should().Be(TimeSpan.Zero, "the first link is sent right after connecting");
        recordedAt[^1].Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(4));
        recordedAt.Zip(recordedAt.Skip(1), (a, b) => b - a).Max()
            .Should().BeLessThan(TimeSpan.FromHours(1), "the recorded origin expires after an hour");
    }

    [Test]
    public async Task LoginOriginIsOnlyRecordedWhileLoggedOut()
    {
        OverrideEmptySettings();
        var records = 0;
        var recordsWhileLoggedIn = 0;
        var refreshes = 0;
        var waited = new TaskCompletionSource();
        lifesycle.OnRecordLoginOrigin = () => records++;
        lifesycle.LoginPromptDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        var setupDone = new TaskCompletionSource();
        lifesycle.LoginOriginDelay = async (_, token) =>
        {
            await setupDone.Task; // setup assigns UserId as well
            refreshes++;
            if (refreshes == 1)
                lifesycle.UserId = SelfUpdatingValue<string>.CreateNoUpdate("5");
            if (refreshes == 2)
            {
                recordsWhileLoggedIn = records;
                lifesycle.UserId = SelfUpdatingValue<string>.CreateNoUpdate((string)null);
            }
            if (refreshes < 3)
                return;
            waited.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        await IgnoreFailure(lifesycle.SetupConnectionSettings(StringId));
        setupDone.SetResult();
        await waited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifesycle.Dispose();

        recordsWhileLoggedIn.Should().Be(1, "a logged in session needs no origin");
        records.Should().Be(2, "logging out without reconnecting has to record the origin again");
    }

    [Test]
    public async Task LogoutRecordsLoginOriginWithoutWaitingForTheNextRefresh()
    {
        OverrideEmptySettings();
        lifesycle.LoginPromptDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        lifesycle.LoginOriginDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        await IgnoreFailure(lifesycle.SetupConnectionSettings(StringId));
        ReceiveUserId("5");
        var recorded = new TaskCompletionSource();
        lifesycle.OnRecordLoginOrigin = () => recorded.TrySetResult();

        ReceiveUserId(null);

        await recorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifesycle.Dispose();
    }

    [TestCase("5", Description = "signed in when the mod connected")]
    [TestCase(null, Description = "signed in later on")]
    public async Task AuthorizingAnotherAccountClosesTheConnection(string userOnConnect)
    {
        var api = OverrideEmptySettings(userOnConnect);
        lifesycle.SkipAccountInfoUpdate = true;
        lifesycle.LoginPromptDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        lifesycle.LoginOriginDelay = (_, token) => Task.Delay(Timeout.Infinite, token);
        await IgnoreFailure(lifesycle.SetupConnectionSettings(StringId));
        ReceiveUserId("5");

        ReceiveUserId("6");

        lifesycle.UserId.Value.Should().Be("5", "settings, tier and subscriptions of this connection belong to that account");
        for (int i = 0; i < 300 && socket.ConSpan.GetTagItem("force close") == null; i++)
            await Task.Delay(50);
        socket.ConSpan.GetTagItem("force close").Should().Be(true, "the mod reconnects and loads the new account");
        socket.Messages.SelectMany(m => m).Should().ContainSingle(p => p.text.Contains("another account"));
        api.Verify(a => a.GetSettingWithHttpInfoAsync("6", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        lifesycle.Dispose();
    }

    [TestCase("5")]
    [TestCase(null)]
    public void SameAccountAndLogoutKeepTheConnection(string userId)
    {
        lifesycle.UserId = SelfUpdatingValue<string>.CreateNoUpdate("5");

        lifesycle.ReconnectForOtherAccount(userId).Should().BeFalse();
    }

    /// <summary>Changes the user id the way the settings subscription does, which is internal to the shared library</summary>
    private void ReceiveUserId(string userId) =>
        typeof(SelfUpdatingValue<string>)
            .GetMethod("Receive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(lifesycle.UserId, [int.MaxValue, userId]);

    /// <summary>The rest of the setup needs services which are irrelevant here</summary>
    private static async Task IgnoreFailure(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e)
        {
            NUnit.Framework.TestContext.Out.WriteLine("setup stopped with " + e.Message);
        }
    }

    private static void OverrideSettings(Func<string, string> valueForKey)
    {
        var api = new Mock<ISettingsApi>();
        api.Setup(a => a.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string key, int _, CancellationToken _) =>
                new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, valueForKey(key)));
        DiHandler.OverrideService<SettingsService, SettingsService>(
            new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, api.Object));
    }

    private static Mock<ISettingsApi> OverrideEmptySettings(string userId = null)
    {
        var api = new Mock<ISettingsApi>();
        api.Setup(a => a.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.NoContent, null));
        if (userId != null)
            api.Setup(a => a.GetSettingWithHttpInfoAsync(StringId, "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, JsonConvert.SerializeObject(userId)));
        DiHandler.OverrideService<SettingsService, SettingsService>(
            new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, api.Object));
        return api;
    }

    [Test]
    public async Task DisposeWhileSubscribingToSettingsReleasesTheCreatedValues()
    {
        var gate = new TaskCompletionSource<Settings.Client.Client.ApiResponse<string>>();
        var api = new Mock<ISettingsApi>();
        api.Setup(a => a.GetSettingWithHttpInfoAsync("7", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string key, int _, CancellationToken _) => key == "accountInfo"
                ? gate.Task
                : Task.FromResult(new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.NoContent, null)));
        var settings = new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, api.Object);
        DiHandler.OverrideService<SettingsService, SettingsService>(settings);

        var subscribing = lifesycle.SubscribeSettings("7");
        lifesycle.Dispose();
        gate.SetResult(new(HttpStatusCode.OK, JsonConvert.SerializeObject(new AccountInfo { UserId = "7" })));
        await subscribing.WaitAsync(TimeSpan.FromSeconds(5));

        lifesycle.AccountInfo.Value.Should().BeNull("a value created after dispose has to be disposed again");
        lifesycle.FlipSettings.Should().BeNull();
    }

    [TestCase("userId")]
    [TestCase("accountInfo")]
    [TestCase("flipSettings")]
    [TestCase("accountSettings")]
    public async Task SetupContinuesOnceTheSettingsStoreIsBack(string failingKey)
    {
        var storeIsDown = true;
        OverrideSettings(key => storeIsDown && key == failingKey
            ? throw new Exception("redis is restarting")
            : key == "userId" ? "\"7\"" : "{}");
        lifesycle.SkipAccountInfoUpdate = true;
        lifesycle.LoadRetryDelay = (_, _) =>
        {
            storeIsDown = false;
            return Task.CompletedTask;
        };

        await IgnoreFailure(lifesycle.SetupConnectionSettings(StringId));

        storeIsDown.Should().BeFalse("the failed load is retried");
        lifesycle.UserId.Value.Should().Be("7");
        lifesycle.AccountInfo.Value.Should().NotBeNull();
        lifesycle.FlipSettings.Value.Should().NotBeNull();
        lifesycle.AccountSettings.Value.Should().NotBeNull();
        lifesycle.Dispose();
    }

    [Test]
    public async Task ClosedConnectionStopsRetryingToLoadSettings()
    {
        var retries = 0;
        OverrideSettings(_ => throw new Exception("redis is down"));
        lifesycle.LoadRetryDelay = (_, token) =>
        {
            retries++;
            lifesycle.Dispose();
            return Task.Delay(Timeout.Infinite, token);
        };

        await FluentActions.Awaiting(() => lifesycle.SetupConnectionSettings(StringId).WaitAsync(TimeSpan.FromSeconds(20)))
            .Should().ThrowAsync<OperationCanceledException>();

        retries.Should().Be(1);
    }

    [Test]
    public async Task ClosingDuringARetryReleasesTheValuesThatAlreadyLoaded()
    {
        OverrideSettings(key => key == "accountInfo" ? throw new Exception("redis is restarting") : "{}");
        lifesycle.LoadRetryDelay = (_, token) =>
        {
            lifesycle.Dispose();
            return Task.Delay(Timeout.Infinite, token);
        };

        await FluentActions.Awaiting(() => lifesycle.SubscribeSettings("7").WaitAsync(TimeSpan.FromSeconds(20)))
            .Should().ThrowAsync<OperationCanceledException>();

        lifesycle.LoadedFlipSettings.Should().NotBeNull("the other values loaded while the account info was retried");
        SpinWait.SpinUntil(() => lifesycle.LoadedFlipSettings.Value == null, TimeSpan.FromSeconds(5))
            .Should().BeTrue("nobody else can release a value the session never adopted");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FailedAccountUpdateIsOnlyReportedForOpenConnections(bool closesDuringSetup)
    {
        var traced = new TracedSocket();
        var session = new ExposedLifecycle(traced);
        traced.SetLifecycle(session);
        session.UserId = SelfUpdatingValue<string>.CreateNoUpdate("7");
        var tier = new Mock<IAccountTierManager>();
        tier.SetupSequence(t => t.GetCurrentCached())
            .ReturnsAsync(AccountTier.NONE)
            .Returns(() =>
            {
                if (closesDuringSetup)
                    session.Dispose();
                throw new Exception("failed while loading");
            });
        session.TierManager = tier.Object;

        await session.ApplyAccountInfo(new AccountInfo { UserId = "7" });

        traced.Errors.Any(e => e.Message == "failed while loading").Should().Be(!closesDuringSetup);
        traced.Texts.Any(t => t.Contains("settings could not be loaded")).Should().Be(!closesDuringSetup);
        session.Dispose();
    }

    [Test]
    public async Task SettingsSubscriptionCleanupHandlesFaultedAndMissingTasks()
    {
        SettingsService.UnsubscribeQuietly(null);
        SettingsService.UnsubscribeQuietly(Task.FromException<StackExchange.Redis.ChannelMessageQueue>(new Exception("x")));
        SettingsService.UnsubscribeQuietly(Task.FromResult<StackExchange.Redis.ChannelMessageQueue>(null));
        await Task.Delay(50);
    }

    private class TracedSocket : TestSocket
    {
        public override System.Diagnostics.Activity CreateActivity(string name, System.Diagnostics.Activity parent = null) => new(name);
        public List<string> Texts { get; } = [];
        public override void SendMessage(string text, string clickAction = null, string hoverText = null) => Texts.Add(text);
    }

    private class ExposedLifecycle : ModSessionLifesycle
    {
        public bool SkipAccountInfoUpdate { get; set; }
        public SelfUpdatingValue<FlipSettings> LoadedFlipSettings { get; private set; }
        internal override async Task<SelfUpdatingValue<T>> LoadValue<T>(string id, string key, Func<T> defaultGetter = null)
        {
            var loaded = await base.LoadValue(id, key, defaultGetter);
            if (loaded is SelfUpdatingValue<FlipSettings> flipSettings)
                LoadedFlipSettings = flipSettings;
            return loaded;
        }
        protected override Task UpdateAccountInfo(AccountInfo info) => SkipAccountInfoUpdate ? Task.CompletedTask : base.UpdateAccountInfo(info);
        public ExposedLifecycle(MinecraftSocket socket) : base(socket) { }
        public Action OnRecordLoginOrigin { get; set; }
        public Task SubscribeSettings(string userId) => SubToSettings(userId);
        public Task ApplyAccountInfo(AccountInfo info) => UpdateAccountInfo(info);
        internal override Task RecordLoginOrigin(string stringId)
        {
            OnRecordLoginOrigin?.Invoke();
            return Task.CompletedTask;
        }
    }
}
