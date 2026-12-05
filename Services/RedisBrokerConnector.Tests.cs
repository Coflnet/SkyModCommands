#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

public class RedisBrokerConnectorTests
{
    private const string HostA = "first-broker.invalid";
    private const string HostB = "second-broker.invalid";
    private const string PlaceholderSecret = "fictional-test-password";
    private const string EntryA = HostA + ":6379,password=" + PlaceholderSecret + ",abortConnect=true";
    private const string EntryB = HostB + ":6379";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private sealed class CapturingLogger : ILogger
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Error)> Entries = new();
        public bool ThrowOnLog { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (ThrowOnLog)
                throw new InvalidOperationException();
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Mock<IConnectionMultiplexer> Multiplexer(bool connected = true, bool subscriptionConnected = true)
    {
        var subscriber = new Mock<ISubscriber>();
        subscriber.Setup(s => s.IsConnected(RedisChannel.Literal("snipes"))).Returns(subscriptionConnected);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.SetupGet(m => m.IsConnected).Returns(connected);
        multiplexer.Setup(m => m.GetSubscriber(It.IsAny<object>())).Returns(subscriber.Object);
        return multiplexer;
    }

    private static string Host(ConfigurationOptions options) => ((DnsEndPoint)options.EndPoints.Single()).Host;

    [Test]
    public async Task AllConnectedEntriesForceAbortOnConnectFailOffAndLogOneStartupSummary()
    {
        var observedOptions = new ConcurrentQueue<ConfigurationOptions>();
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(options =>
        {
            observedOptions.Enqueue(options);
            return Task.FromResult(Multiplexer().Object);
        }, (_, _) => { }, logger);

        await connector.StartAsync([EntryA, EntryB], CancellationToken.None).WaitAsync(TestTimeout);
        await connector.Completion.WaitAsync(TestTimeout);

        observedOptions.Select(Host).Should().BeEquivalentTo(new[] { HostA, HostB });
        observedOptions.Should().OnlyContain(options => !options.AbortOnConnectFail);
        logger.Entries.Should().ContainSingle(entry => entry.Text.StartsWith("connected to "))
            .Which.Should().Be((LogLevel.Information, "connected to 2 flip redis instances from 2 configured", (Exception?)null));
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
    }

    [Test]
    public async Task ConnectFailuresRetryAfterTenSecondsAndLogOnlyExceptionTypes()
    {
        var redis = Multiplexer();
        var logger = new CapturingLogger();
        var waits = new ConcurrentQueue<TimeSpan>();
        var releaseRetry = NewSignal();
        var attempts = 0;
        var subscriptions = 0;
        using var stop = new CancellationTokenSource();
        var failure = new AggregateException("fictional outer message " + EntryA,
            new RedisConnectionException(ConnectionFailureType.UnableToConnect, "fictional connection message " + PlaceholderSecret),
            new RedisTimeoutException("fictional timeout message " + EntryA, CommandStatus.Sent));
        var connector = new RedisBrokerConnector(_ =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
                throw failure;
            return attempt == 2 ? Task.FromException<IConnectionMultiplexer>(failure) : Task.FromResult(redis.Object);
        }, (_, _) => Interlocked.Increment(ref subscriptions), logger, (duration, token) =>
        {
            waits.Enqueue(duration);
            return releaseRetry.Task.WaitAsync(TestTimeout, token);
        });

        try
        {
            await connector.StartAsync([EntryA], stop.Token).WaitAsync(TestTimeout);
            attempts.Should().Be(1);
            subscriptions.Should().Be(0);
            connector.Completion.IsCompleted.Should().BeFalse();

            releaseRetry.SetResult();
            await connector.Completion.WaitAsync(TestTimeout);

            attempts.Should().Be(3);
            subscriptions.Should().Be(1);
            waits.Should().Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            redis.Verify(m => m.Dispose(), Times.Never());
            logger.Entries.Should().Contain(entry => entry.Text.Contains("AggregateException")
                && entry.Text.Contains("RedisConnectionException(UnableToConnect)")
                && entry.Text.Contains("RedisTimeoutException(Sent)"));
            logger.Entries.Should().OnlyContain(entry => entry.Error == null && !entry.Text.Contains(PlaceholderSecret)
                && !entry.Text.Contains(HostA) && !entry.Text.Contains("fictional"));
        }
        finally
        {
            stop.Cancel();
        }
    }

    [Test]
    public async Task PendingConnectionDoesNotBlockOtherEntryAndContinuesAfterStartupLimit()
    {
        var slow = Multiplexer();
        var fast = Multiplexer();
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastSubscribed = NewSignal();
        var slowSubscribed = NewSignal();
        var releaseLimit = NewSignal();
        var startupLimit = TimeSpan.Zero;
        var logger = new CapturingLogger();
        using var stop = new CancellationTokenSource();
        var connector = new RedisBrokerConnector(
            options => Host(options) == HostA ? pending.Task : Task.FromResult(fast.Object),
            (connection, _) => (ReferenceEquals(connection, fast.Object) ? fastSubscribed : slowSubscribed).TrySetResult(),
            logger, startupWait: async (firstPass, limit, token) =>
            {
                startupLimit = limit;
                if (await Task.WhenAny(firstPass, releaseLimit.Task).WaitAsync(TestTimeout, token) != firstPass)
                    throw new TimeoutException();
            });
        var start = connector.StartAsync([EntryA, EntryB], stop.Token);

        try
        {
            await fastSubscribed.Task.WaitAsync(TestTimeout);
            start.IsCompleted.Should().BeFalse();
            slowSubscribed.Task.IsCompleted.Should().BeFalse();

            releaseLimit.SetResult();
            await start.WaitAsync(TestTimeout);

            startupLimit.Should().Be(TimeSpan.FromSeconds(60));
            logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Text ==
                "connected to only 1 flip redis instances from 2 configured: 0 skipped (indexes []), not connected at indexes [0]");
            connector.Completion.IsCompleted.Should().BeFalse();

            pending.SetResult(slow.Object);
            await connector.Completion.WaitAsync(TestTimeout);
            slowSubscribed.Task.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            stop.Cancel();
            pending.TrySetResult(slow.Object);
        }
    }

    [Test]
    public async Task StartupSummaryUsesCurrentConnectivityAndPreservesOriginalIndexes()
    {
        const string malformed = "malformed-broker.invalid:6379,fictionalUnknownOption=hidden-option-value";
        const string noEndpoint = "password=" + PlaceholderSecret;
        var disconnected = Multiplexer();
        var healthy = Multiplexer();
        var connected = true;
        disconnected.SetupGet(m => m.IsConnected).Returns(() => connected);
        var hosts = new ConcurrentQueue<string>();
        var steps = new ConcurrentQueue<IConnectionMultiplexer>();
        var logger = new CapturingLogger();
        var retries = 0;
        var connector = new RedisBrokerConnector(options =>
        {
            var host = Host(options);
            hosts.Enqueue(host);
            return Task.FromResult(host == HostA ? disconnected.Object : healthy.Object);
        }, (connection, _) =>
        {
            steps.Enqueue(connection);
            if (ReferenceEquals(connection, disconnected.Object))
                connected = false;
        }, logger, (_, _) =>
        {
            Interlocked.Increment(ref retries);
            return Task.CompletedTask;
        });

        await connector.StartAsync([malformed, EntryA, "", noEndpoint, EntryB], CancellationToken.None).WaitAsync(TestTimeout);
        await connector.Completion.WaitAsync(TestTimeout);

        hosts.Should().BeEquivalentTo(new[] { HostA, HostB });
        steps.Should().HaveCount(2)
            .And.ContainSingle(connection => ReferenceEquals(connection, disconnected.Object))
            .And.ContainSingle(connection => ReferenceEquals(connection, healthy.Object));
        retries.Should().Be(0);
        disconnected.Verify(m => m.Dispose(), Times.Never());
        foreach (var index in new[] { 0, 2, 3 })
            logger.Entries.Should().Contain(entry => entry.Text == $"REDIS_FLIP_INSTANCES entry {index} is invalid and will be skipped");
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Text ==
            "connected to only 1 flip redis instances from 5 configured: 3 skipped (indexes [0, 2, 3]), not connected at indexes [1]");
        logger.Entries.Should().OnlyContain(entry => entry.Error == null && !entry.Text.Contains("malformed-broker")
            && !entry.Text.Contains("fictionalUnknownOption") && !entry.Text.Contains("hidden-option-value")
            && !entry.Text.Contains(PlaceholderSecret));
    }

    [Test]
    public async Task StartupDoesNotWaitForStepsOfADisconnectedEntry()
    {
        var disconnected = Multiplexer(connected: false);
        var healthy = Multiplexer();
        using var releaseSteps = new ManualResetEventSlim();
        var stepsDone = 0;
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(
            options => Task.FromResult(Host(options) == HostA ? disconnected.Object : healthy.Object),
            (connection, token) =>
            {
                if (ReferenceEquals(connection, disconnected.Object))
                    releaseSteps.Wait(token);
                Interlocked.Increment(ref stepsDone);
            }, logger);

        try
        {
            await connector.StartAsync([EntryA, EntryB], CancellationToken.None).WaitAsync(TestTimeout);

            connector.Completion.IsCompleted.Should().BeFalse();
            stepsDone.Should().Be(1);
            logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Text ==
                "connected to only 1 flip redis instances from 2 configured: 0 skipped (indexes []), not connected at indexes [0]");
        }
        finally
        {
            releaseSteps.Set();
            await connector.Completion.WaitAsync(TestTimeout);
        }
        stepsDone.Should().Be(2);
    }

    [Test]
    public async Task StartupWaitsForStepsOfAConnectedEntry()
    {
        using var releaseSteps = new ManualResetEventSlim();
        var entered = NewSignal();
        var connector = new RedisBrokerConnector(_ => Task.FromResult(Multiplexer().Object), (_, token) =>
        {
            entered.SetResult();
            releaseSteps.Wait(token);
        }, new CapturingLogger());

        var start = connector.StartAsync([EntryA], CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            start.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseSteps.Set();
            await start.WaitAsync(TestTimeout);
        }
    }

    [Test]
    public async Task EntryWithoutSubscriptionConnectionIsNotReportedAsConnected()
    {
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(
            options => Task.FromResult(Multiplexer(subscriptionConnected: Host(options) != HostA).Object),
            (_, _) => { }, logger);

        await connector.StartAsync([EntryA, EntryB], CancellationToken.None).WaitAsync(TestTimeout);

        logger.Entries.Should().ContainSingle(entry => entry.Text.StartsWith("connected to ")).Which.Text.Should().Be(
            "connected to only 1 flip redis instances from 2 configured: 0 skipped (indexes []), not connected at indexes [0]");
    }

    [Test]
    public async Task CancellationReleasesStartupAndDisposesConnectionThatFinishesLate()
    {
        using var stop = new CancellationTokenSource();
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = NewSignal();
        var late = Multiplexer();
        var subscribe = new Mock<Action<IConnectionMultiplexer, CancellationToken>>();
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(_ =>
        {
            entered.SetResult();
            return pending.Task;
        }, subscribe.Object, logger);
        var start = connector.StartAsync([EntryA], stop.Token);

        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            stop.Cancel();
            await start.WaitAsync(TestTimeout);

            pending.SetResult(late.Object);
            await connector.Completion.WaitAsync(TestTimeout);

            late.Verify(m => m.Dispose(), Times.Once());
            late.VerifyAdd(m => m.ConnectionFailed += It.IsAny<EventHandler<ConnectionFailedEventArgs>>(), Times.Never());
            late.VerifyAdd(m => m.ConnectionRestored += It.IsAny<EventHandler<ConnectionFailedEventArgs>>(), Times.Never());
            subscribe.VerifyNoOtherCalls();
            logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            stop.Cancel();
            pending.TrySetResult(late.Object);
        }
    }

    [Test]
    public async Task CancellationDuringRetryDelayPreventsAnotherConnect()
    {
        using var stop = new CancellationTokenSource();
        var enteredDelay = NewSignal();
        var releaseDelay = NewSignal();
        var attempts = 0;
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new TimeoutException();
        }, (_, _) => { }, logger, (_, token) =>
        {
            enteredDelay.TrySetResult();
            return releaseDelay.Task.WaitAsync(token);
        });

        try
        {
            var start = connector.StartAsync([EntryA], stop.Token);
            await enteredDelay.Task.WaitAsync(TestTimeout);
            await start.WaitAsync(TestTimeout);
            var startupLogCount = logger.Entries.Count;

            stop.Cancel();
            await connector.Completion.WaitAsync(TestTimeout);

            attempts.Should().Be(1);
            logger.Entries.Should().HaveCount(startupLogCount);
        }
        finally
        {
            stop.Cancel();
            releaseDelay.TrySetResult();
        }
    }

    [Test]
    public async Task SubscriptionConnectionEventsAreRegisteredBeforeStepsAndLogOnlyIndexAndType()
    {
        var redis = Multiplexer();
        var logger = new CapturingLogger();
        var connector = new RedisBrokerConnector(_ => Task.FromResult(redis.Object), (_, _) =>
        {
            RaiseEvents(ConnectionType.Interactive);
            RaiseEvents(ConnectionType.Subscription);
        }, logger);

        await connector.StartAsync(["", EntryA], CancellationToken.None).WaitAsync(TestTimeout);
        await connector.Completion.WaitAsync(TestTimeout);

        logger.Entries.Where(entry => entry.Text.StartsWith("redis flip instance ")).Should().Equal(
            (LogLevel.Warning, "redis flip instance 1 Subscription connection failed", (Exception?)null),
            (LogLevel.Information, "redis flip instance 1 Subscription connection restored", (Exception?)null));
        logger.Entries.Should().OnlyContain(entry => entry.Error == null && !entry.Text.Contains(HostA)
            && !entry.Text.Contains(PlaceholderSecret) && !entry.Text.Contains("Interactive"));

        logger.ThrowOnLog = true;
        RaiseEvents(ConnectionType.Subscription);

        void RaiseEvents(ConnectionType type)
        {
            var args = new ConnectionFailedEventArgs(redis.Object, new DnsEndPoint(HostA, 6379),
                type, ConnectionFailureType.UnableToConnect, new InvalidOperationException(EntryA), PlaceholderSecret);
            redis.Raise(m => m.ConnectionFailed += null, redis.Object, args);
            redis.Raise(m => m.ConnectionRestored += null, redis.Object, args);
        }
    }
}
