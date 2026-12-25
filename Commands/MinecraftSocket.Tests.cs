using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using AwesomeAssertions;
using System.Collections.Concurrent;
using Newtonsoft.Json;
using Coflnet.Sky.Core;
using WebSocketSharp;
using WebSocketSharp.Net.WebSockets;
using WebSocketSharp.Server;

namespace Coflnet.Sky.ModCommands.Tests;

public class MinecraftSocketTests
{
    [TestCase(11, 60, 11)]
    [TestCase(5, 5, 5)]
    [TestCase(51, 60, 51)]
    public async Task TestTimer(int updateIn, int countdown, int expected)
    {
        DiHandler.ResetProvider();
        DiHandler.OverrideService<IAhActive, IAhActive>(new Mock<IAhActive>().Object);
        var mockSocket = new Mock<MinecraftSocket>();
        var config = new Mock<IConfiguration>();
        mockSocket.Setup(s => s.GetService<FlipTrackingService>())
            .Returns(new FlipTrackingService(null, null, config.Object, null, null, null, null, null, null, null));
        var session = new Mock<ModSessionLifesycle>(mockSocket.Object);
        session.Setup(s => s.StartTimer(It.IsAny<int>(), It.IsAny<string>()));
        var socket = new TestSocket(session.Object);
        socket.SetNextFlipTime(DateTime.UtcNow + TimeSpan.FromSeconds(updateIn));
        socket.ScheduleTimer(new ModSettings() { TimerSeconds = countdown });
        await Task.Delay(10).ConfigureAwait(false);
        session.Verify(s => s.StartTimer(It.Is<double>(v => Math.Round(v, 1) == expected), It.IsAny<string>()), Times.Once);
    }

    [Test]
    public void UpdateBeforeSessionSetupSkipsHouseKeeping()
    {
        var socket = new SpanRecordingSocket();
        Assert.DoesNotThrow(socket.TenSecBeforeUpdate);
    }

    [Test]
    public void Compare()
    {
        var dictionary = new ConcurrentDictionary<IFlipConnection, DateTime>();
        dictionary.TryAdd(new MinecraftSocket(), DateTime.UtcNow);
        dictionary.TryAdd(new MinecraftSocket(), DateTime.UtcNow);
        Assert.That(dictionary.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task StoresExactCommandForPremiumPlusRetry()
    {
        var session = new Mock<ModSessionLifesycle>(new Mock<MinecraftSocket>().Object);
        var socket = new TestSocket(session.Object);

        await socket.InvokeCommand(
            new Response("premiumPlusTest", JsonConvert.SerializeObject("sort attribute 2")),
            new PremiumPlusTestCommand());

        Assert.That(socket.TakePremiumPlusRetryCommand(), Is.EqualTo("/cofl premiumplustest sort attribute 2"));
        Assert.That(socket.TakePremiumPlusRetryCommand(), Is.Null);
    }

    [Test]
    public void RegistersProxySyncOnlyOnce()
    {
        var socket = new MinecraftSocket();
        var registrations = 0;

        Parallel.For(0, 20, _ =>
        {
            if (socket.TryRegisterProxySync())
                Interlocked.Increment(ref registrations);
        });

        Assert.That(registrations, Is.EqualTo(1));
    }

    [TestCase("\"NewName\"", "NewName")]
    [TestCase("", "OldName")]
    public async Task FindsRenamedPlayerByOldName(string storedName, string expectedName)
    {
        var uuid = Guid.NewGuid();
        var names = new Mock<IPlayerNameApi>();
        names.Setup(n => n.PlayerNameNameUuidGetAsync(uuid.ToString("N"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedName);
        var socket = SocketWithState("OldName", uuid);
        socket.Setup(s => s.GetService<PlayerNameService>())
            .Returns(new PlayerNameService(names.Object, NullLogger<PlayerNameService>.Instance));

        var profile = await socket.Object.GetProfileByOldName("OldName");

        Assert.That(profile.Id, Is.EqualTo(uuid.ToString("N")));
        Assert.That(profile.Name, Is.EqualTo(expectedName));
    }

    [Test]
    public void NameWithoutStoredUuidIsNotFound()
    {
        var socket = SocketWithState("Typo", Guid.Empty);

        Assert.ThrowsAsync<CoflnetException>(() => socket.Object.GetProfileByOldName("Typo"));
    }

    private static Mock<MinecraftSocket> SocketWithState(string name, Guid uuid)
    {
        var states = new Mock<IPlayerStateApi>();
        states.Setup(s => s.PlayerStatePlayerIdGetAsync(name, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateObject(mcInfo: new McInfo(uuid)));
        var socket = new Mock<MinecraftSocket>();
        socket.Setup(s => s.GetService<IPlayerStateApi>()).Returns(states.Object);
        return socket;
    }

    [Test]
    public async Task ReportsFailedCommandAsSingleErrorSpan()
    {
        var socket = new SpanRecordingSocket();

        await socket.InvokeCommand(new Response("failing", "\"\""), new FailingCommand(new InvalidOperationException("broken")));

        Assert.That(socket.ErrorSpans, Is.EqualTo(new[] { "error" }));
    }

    [Test]
    public async Task ReportsRejectedCommandWithoutErrorSpan()
    {
        var socket = new SpanRecordingSocket();

        await socket.InvokeCommand(new Response("failing", "\"\""), new FailingCommand(new CoflnetException("invalid_usage", "usage /cofl failing")));

        Assert.That(socket.ErrorSpans, Is.Empty);
        Assert.That(socket.Spans.Select(s => s.OperationName), Is.EqualTo(new[] { "rejected" }));
    }

    [Test]
    public async Task KeepsErrorSpanForFailureWithUserMessage()
    {
        var socket = new SpanRecordingSocket();

        await socket.InvokeCommand(new Response("failing", "\"\""), new FailingCommand(new CoflnetException("purchase_unavailable", "checkout is unavailable")));

        Assert.That(socket.ErrorSpans, Is.EqualTo(new[] { "error" }));
    }

    private sealed class FailingCommand(Exception failure) : McCommand
    {
        public override Task Execute(MinecraftSocket socket, string arguments)
        {
            throw failure;
        }
    }

    [TestCase("2.0.0", typeof(BinGuiVersionAdapter))]
    [TestCase("2.0.0-pre1", typeof(BinGuiVersionAdapter))]
    [TestCase("2.0.1", typeof(BinGuiVersionAdapter))]
    [TestCase("2.1.0", typeof(BinGuiVersionAdapter))]
    [TestCase("2.3.12", typeof(BinGuiVersionAdapter))]
    [TestCase("2.1.0-pre1", typeof(BinGuiVersionAdapter))]
    [TestCase("af-2.0.1", typeof(FullAfVersionAdapter))]
    [TestCase("3.0.0", typeof(FirstModVersionAdapter))]
    [TestCase("unknown", typeof(FirstModVersionAdapter))]
    public void ModVersionSelectsAdapter(string version, Type expected)
    {
        // the default adapter sends an update hint on creation, which needs a session
        var socket = new SpanRecordingSocket(new() { { "player", "test" }, { "SId", "test" }, { "version", version } });
        Assert.That(socket.SetupModAdapterForTest(), Is.TypeOf(expected));
    }

    private sealed class SpanRecordingSocket : TestSocket
    {
        private readonly FlipperService flipperService = new(null, null);
        public List<Activity> Spans { get; } = new();
        public IEnumerable<string> ErrorSpans => Spans
            .Where(s => s.Tags.Any(t => t.Key == "error" && t.Value == "true"))
            .Select(s => s.OperationName);

        public SpanRecordingSocket(NameValueCollection query = null) : base(null)
        {
            var context = new Mock<WebSocketContext>();
            context.Setup(c => c.QueryString).Returns(query ?? new NameValueCollection());
            SetSessionField("_context", context.Object);
            SetSessionField("_websocket", new WebSocket("ws://localhost"));
        }

        /// <summary>
        /// Error reporting reads the query string and replies to the client, both need a started session
        /// </summary>
        private void SetSessionField(string name, object value)
        {
            typeof(WebSocketBehavior).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(this, value);
        }

        public override Activity CreateActivity(string name, Activity parent = null)
        {
            var span = new Activity(name);
            if (name != "removing")
                Spans.Add(span);
            return span;
        }

        public override T GetService<T>()
        {
            return flipperService as T ?? base.GetService<T>();
        }

        public IModVersionAdapter SetupModAdapterForTest()
        {
            SetupModAdapter();
            return ModAdapter;
        }
    }

    private sealed class PremiumPlusTestCommand : McCommand
    {
        public override Task Execute(MinecraftSocket socket, string arguments)
        {
            socket.StoreCurrentCommandForPremiumPlusRetry();
            return Task.CompletedTask;
        }
    }

    public class TestSocket : MinecraftSocket
    {
        public override bool IsClosed => false;
        public void SetNextFlipTime(DateTime time)
        {
            NextFlipTime = time;
        }
        public TestSocket(ModSessionLifesycle session)
        {
            sessionLifesycle = session;
        }
    }
}

public class FlipStreamTests
{
    //[Test]
    public async Task LoadTest()
    {
        IServiceCollection collection = new ServiceCollection();
        var builder = new ConfigurationBuilder();
        builder.AddInMemoryCollection(new Dictionary<string, string>() { { "API_BASE_URL", "http://no" } });
        collection.AddSingleton<IConfiguration>((a) => builder.Build());
        collection.AddLogging();
        collection.AddCoflService();
        var provider = collection.BuildServiceProvider();
        var socket = new MinecraftSocket();
        socket.SetLifecycleVersion("1.4.2-Alpha");
        socket.sessionLifesycle.FlipSettings = await SelfUpdatingValue<FlipSettings>.CreateNoUpdate(() => new FlipSettings());
        socket.sessionLifesycle.AccountInfo = await SelfUpdatingValue<AccountInfo>.CreateNoUpdate(() => new AccountInfo() { });
        provider.GetRequiredService<FlipperService>().AddConnection(socket);

        //_ = Task.Run(async () =>
        // {
        for (int i = 0; i < 1000; i++)
        {
            await provider.GetRequiredService<FlipperService>().DeliverLowPricedAuction(new Core.LowPricedAuction() { Auction = new(), Finder = Core.LowPricedAuction.FinderType.SNIPER });
        }
        // });
        await Task.Delay(10);
        Assert.That(socket.TopBlocked.Count, Is.GreaterThanOrEqualTo(500));

    }

    [TestCase("\"hello world\"", "/cofl test hello world")]
    [TestCase("hello", "/cofl test hello")]
    [TestCase("\"\"", "/cofl test")]
    [TestCase("null", "/cofl test")]
    [TestCase("[\"a\",\"b\"]", "/cofl test [\"a\",\"b\"]")]
    [TestCase("{\"a\":1}", "/cofl test {\"a\":1}")]
    [TestCase("  [1,2]", "/cofl test   [1,2]")]
    public void FormatCommandKeepsBehaviour(string data, string expected)
    {
        MinecraftSocket.FormatCommand(new TestCommand(), data).Should().Be(expected);
    }

    [Test]
    public void FormatCommandDoesNotThrowForJsonArrays()
    {
        var thrown = 0;
        void Count(object? s, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) => Interlocked.Increment(ref thrown);
        AppDomain.CurrentDomain.FirstChanceException += Count;
        try
        {
            for (var i = 0; i < 10; i++)
                MinecraftSocket.FormatCommand(new TestCommand(), "[\"a\"]");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Count;
        }
        thrown.Should().Be(0);
    }

    [Test]
    [NonParallelizable]
    public async Task UpdateStartDoesNotForceGarbageCollection()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MinecraftSocket).TypeHandle);
        var field = typeof(MinecraftSocket).GetField("NextUpdateStart", BindingFlags.NonPublic | BindingFlags.Static);
        Action? handlers = null;
        for (var i = 0; i < 100 && handlers == null; i++)
        {
            handlers = (Action?)field!.GetValue(null);
            await Task.Delay(50);
        }
        handlers.Should().NotBeNull();

        var before = GC.CollectionCount(2);
        handlers!.GetInvocationList().Cast<Action>().Where(h => h.Method.DeclaringType!.DeclaringType == typeof(MinecraftSocket)
            && h.Method.Name.Contains("cctor")).ToList().ForEach(h => h());

        (GC.CollectionCount(2) - before).Should().Be(0);
    }

    [TestCase(-1)]
    [TestCase(-59500)]
    [TestCase(-1.5)]
    [TestCase(-5)]
    [TestCase(-0.2)]
    [TestCase(-61000)]
    public void DelayUntilNeverNegative(double offsetMs)
    {
        var now = new DateTime(2026, 12, 14, 12, 0, 30, DateTimeKind.Utc);
        var delay = TimerRefresh.DelayUntil(now.AddMilliseconds(offsetMs), now, now.AddSeconds(-58));
        delay.Should().BeGreaterThan(TimeSpan.Zero);
        delay.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
    }

    [Test]
    public void DelayUntilKeepsPositiveDelay()
    {
        var now = new DateTime(2026, 12, 14, 12, 0, 30, DateTimeKind.Utc);
        TimerRefresh.DelayUntil(now.AddSeconds(7), now, now).Should().Be(TimeSpan.FromSeconds(7));
    }

    [Test]
    public void DelayUntilKeepsImminentUpdateAfterSlowLookup()
    {
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        var now = firedAt.AddMilliseconds(58_500);
        var due = firedAt.AddMilliseconds(59_200);

        TimerRefresh.DelayUntil(due, now, firedAt).Should().Be(TimeSpan.FromMilliseconds(700));
    }

    [Test]
    public void DelayUntilFiresImmediatelyWhenLookupFinishesJustLate()
    {
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        var due = firedAt.AddMilliseconds(59_200);
        var now = firedAt.AddMilliseconds(59_300);

        TimerRefresh.DelayUntil(due, now, firedAt).Should().Be(TimeSpan.FromMilliseconds(1));
    }

    [TestCase(0)]
    [TestCase(2)]
    [TestCase(999)]
    [TestCase(2000)]
    [TestCase(5000)]
    public void DelayUntilSkipsTheDueTimeThatJustFired(double offsetMs)
    {
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        var due = firedAt.AddMilliseconds(offsetMs);
        TimerRefresh.DelayUntil(due, firedAt, firedAt).Should().Be(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(offsetMs));
    }

    [TestCase(8000, 50, 51950)]
    [TestCase(5500, 5500, 49000)]
    [TestCase(68000, 50, 51950)]
    [TestCase(55000, 50, 64950)]
    public void DelayUntilSkipsWarningsCoveredByLateFiring(int latenessMs, int lookupMs, int expectedMs)
    {
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        var due = firedAt.AddMilliseconds(-latenessMs);
        var now = firedAt.AddMilliseconds(lookupMs);

        TimerRefresh.DelayUntil(due, now, firedAt).Should().Be(TimeSpan.FromMilliseconds(expectedMs));
    }

    [Test]
    public void SuppressedFallbackKeepsNextFlipTime()
    {
        var timer = new TimerRefresh();
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        timer.OnTimer(firedAt, null, () => Task.CompletedTask);
        timer.OnTimer(firedAt.AddSeconds(5), null, () => Task.CompletedTask);

        Assert.That(timer.NextFlipTime, Is.EqualTo(firedAt.AddSeconds(70)));
    }

    [Test]
    public void TimerBroadcastsAgainAfterClockMovesBackwards()
    {
        var clock = new Mock<System.TimeProvider> { CallBase = true };
        clock.SetupSequence(c => c.GetTimestamp()).Returns(0).Returns(Stopwatch.Frequency * 60);
        var timer = new TimerRefresh(clock.Object);
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        var broadcasts = 0;
        timer.OnTimer(firedAt, () => broadcasts++, () => Task.CompletedTask);
        timer.OnTimer(firedAt.AddMinutes(-2), () => broadcasts++, () => Task.CompletedTask);

        Assert.That(broadcasts, Is.EqualTo(2));
    }

    [Test]
    public void TimerChangedWithLateDueTimeStillFires()
    {
        var now = DateTime.UtcNow;
        using var fired = new ManualResetEventSlim();
        using var timer = new Timer(_ => fired.Set(), null, Timeout.Infinite, Timeout.Infinite);
        var delay = TimerRefresh.DelayUntil(now.AddMilliseconds(-1), now, now.AddSeconds(-58));
        timer.Change(delay, TimeSpan.FromMilliseconds(50));
        fired.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    [Test]
    public async Task RefreshTimerSetsGaugeEvenWhenUpdateTimeFails()
    {
        var gaugeSet = false;
        Func<Task<DateTime>> failing = () => throw new InvalidOperationException("updater down");
        var act = () => new TimerRefresh().RefreshTimer(failing, () => gaugeSet = true, _ => { });
        await act.Should().ThrowAsync<InvalidOperationException>();
        gaugeSet.Should().BeTrue();
    }

    [Test]
    public async Task RefreshTimerPassesNonNegativeDelay()
    {
        TimeSpan? changed = null;
        await new TimerRefresh().RefreshTimer(() => Task.FromResult(DateTime.UtcNow.AddMilliseconds(-1)), () => { }, d => changed = d);
        changed.Should().NotBeNull();
        changed!.Value.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task RefreshTimerBoundsWaitForUnresponsiveRetriever()
    {
        var pending = new TaskCompletionSource<DateTime>();
        var refresh = new TimerRefresh().RefreshTimer(() => pending.Task, () => { }, _ => { },
            timeout: TimeSpan.Zero);

        Assert.That(refresh.IsCompleted, Is.True);
        Func<Task> wait = () => refresh;
        await wait.Should().ThrowAsync<TimeoutException>();
        pending.SetResult(DateTime.UtcNow);
    }

    [Test]
    public async Task RefreshTimerKeepsOneLookupUntilItActuallyCompletes()
    {
        var timer = new TimerRefresh();
        var pending = new TaskCompletionSource<DateTime>();
        var lookups = 0;
        var gaugeUpdates = 0;
        var changes = 0;
        Task Refresh() => timer.RefreshTimer(() => ++lookups == 1 ? pending.Task : Task.FromResult(DateTime.UtcNow),
            () => gaugeUpdates++, _ => changes++, timeout: TimeSpan.FromMilliseconds(50));

        var first = Refresh();
        await Refresh();
        Assert.That(lookups, Is.EqualTo(1));
        Func<Task> wait = () => first.WaitAsync(TimeSpan.FromSeconds(2));
        await wait.Should().ThrowAsync<TimeoutException>();
        Assert.That(first.IsFaulted, Is.True);
        await Refresh();
        Assert.That(lookups, Is.EqualTo(1));
        Assert.That(gaugeUpdates, Is.EqualTo(3));

        pending.SetResult(DateTime.UtcNow);
        await Refresh();
        Assert.That(lookups, Is.EqualTo(2));
        Assert.That(changes, Is.EqualTo(2));
    }

    [TestCase(12, 12)]
    [TestCase(2, 62)]
    public async Task RefreshTimerRealignsAfterTimeout(int dueInSeconds, int expectedDelaySeconds)
    {
        var clock = new Mock<System.TimeProvider> { CallBase = true };
        var timer = new TimerRefresh(clock.Object);
        var pending = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<TimeSpan>();
        Func<Task> refresh = () => timer.RefreshTimer(() => pending.Task, () => { }, changed.SetResult, timeout: TimeSpan.Zero);
        await refresh.Should().ThrowAsync<TimeoutException>();

        var now = new DateTime(2026, 12, 14, 12, 1, 0, DateTimeKind.Utc);
        clock.Setup(c => c.GetUtcNow()).Returns(now);
        timer.OnTimer(now, null, () => Task.CompletedTask);
        pending.SetResult(now.AddSeconds(dueInSeconds));

        var delay = await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(expectedDelaySeconds)));
    }

    [Test]
    public async Task RefreshTimerUsesLatestFiringWhileLookupIsPending()
    {
        var timer = new TimerRefresh();
        var pending = new TaskCompletionSource<DateTime>();
        TimeSpan delay = default;
        var refresh = timer.RefreshTimer(() => pending.Task, () => { }, d => delay = d);

        var firedAt = DateTime.UtcNow;
        timer.OnTimer(firedAt, null, () => Task.CompletedTask);
        pending.SetResult(firedAt.AddSeconds(2));
        await refresh;

        Assert.That(delay, Is.GreaterThan(TimeSpan.FromSeconds(55)));
    }

    [TestCase(9)]
    [TestCase(7209)]
    public async Task RefreshTimerRealignsAfterClockMovesBackwards(int dueInSeconds)
    {
        var refresh = new TimerRefresh();
        var pending = new TaskCompletionSource<DateTime>();
        var period = TimeSpan.FromMinutes(1);
        using var timer = new Timer(_ => { }, null, period, period);
        TimeSpan delay = default;
        refresh.OnTimer(DateTime.UtcNow.AddHours(2).AddSeconds(-1), null, () => Task.CompletedTask);
        var lookup = refresh.RefreshTimer(() => pending.Task, () => { }, d =>
        {
            delay = d;
            timer.Change(d, period);
        });

        // The lookup can return a warning from either side of the two-hour clock step.
        var now = DateTime.UtcNow;
        pending.SetResult(now.AddSeconds(dueInSeconds));
        await lookup;

        Assert.That(delay, Is.InRange(now.AddSeconds(9) - DateTime.UtcNow, TimeSpan.FromSeconds(9)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RefreshTimerBroadcastsOnceWhenFallbackStartsDuringChange(bool alignedFirst)
    {
        var refresh = new TimerRefresh();
        var broadcasts = 0;
        using var fallbackStarted = new ManualResetEventSlim();
        using var alignedFinished = new ManualResetEventSlim(!alignedFirst);
        using var completed = new CountdownEvent(2);
        using var timer = new Timer(_ =>
        {
            var firedAt = DateTime.UtcNow;
            if (!fallbackStarted.IsSet)
            {
                fallbackStarted.Set();
                if (!alignedFinished.Wait(TimeSpan.FromSeconds(5)))
                    return;
            }
            refresh.OnTimer(firedAt, () => Interlocked.Increment(ref broadcasts), () => Task.CompletedTask);
            alignedFinished.Set();
            completed.Signal();
        });

        await refresh.RefreshTimer(() => Task.FromResult(DateTime.UtcNow.AddMilliseconds(120)), () => { }, delay =>
        {
            // Start the fallback after the delay was computed but before the timer is rearmed.
            timer.Change(0, Timeout.Infinite);
            Assert.That(fallbackStarted.Wait(TimeSpan.FromSeconds(5)), Is.True);
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        });

        Assert.That(completed.Wait(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(broadcasts, Is.EqualTo(1));
    }

    [Test]
    public void ThrowingUpdateSubscriberCannotSkipGaugeOrLaterSubscribers()
    {
        var gaugeUpdated = false;
        var notified = false;
        Action handlers = () => throw new InvalidOperationException("socket failed");
        handlers += () => notified = true;

        var timer = new TimerRefresh();
        var firedAt = new DateTime(2026, 12, 14, 12, 0, 10, DateTimeKind.Utc);
        timer.OnTimer(firedAt, handlers,
            () => timer.RefreshTimer(() => Task.FromResult(DateTime.UtcNow), () => gaugeUpdated = true, _ => { }));

        Assert.That(gaugeUpdated, Is.True);
        Assert.That(notified, Is.True);
    }

    private class TestCommand : McCommand
    {
        public override Task Execute(MinecraftSocket socket, string arguments) => Task.CompletedTask;
        public new string Slug => "test";
    }
}
