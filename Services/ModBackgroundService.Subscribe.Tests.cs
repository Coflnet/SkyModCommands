#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

public class ModBackgroundServiceSubscribeTests
{
    private const string GetSubscriber = "get subscriber";
    private const string Tracker = "subscribe flip match tracker";
    private const string Snipes = "subscribe snipes";
    private const string Info = "log subscribed endpoint";
    private const string Beat = "subscribe heart beat";
    private const string Loops = "start background loops";
    private const string Entry = "configured-broker.invalid:6379,password=fictional-secret";
    private const string PrivateMessage = "fictional server reply containing " + Entry;
    private static readonly string[] Steps = [GetSubscriber, Tracker, Snipes, Info, Beat, Loops];
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    public enum Failure { Timeout, Connection, Server }

    private sealed class CountingService(ILogger<ModBackgroundService> logger, Action onStart)
        : ModBackgroundService(null!, null!, logger, null!, null, null!, null!, null!, null!,
            new RedisFlipMatchTracker(null!, NullLogger<RedisFlipMatchTracker>.Instance, "test"))
    {
        public ISubscriber? LoopSubscriber { get; private set; }

        internal override void StartBackgroundLoops(IConnectionMultiplexer multiplexer, ISubscriber? subscriber, CancellationToken stoppingToken)
        {
            LoopSubscriber = subscriber;
            onStart();
        }
    }

    private sealed class CapturingLogger : ILogger<ModBackgroundService>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Error)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private static (Mock<IConnectionMultiplexer> Multiplexer, ISubscriber Subscriber, CountingService Service) MockStartup(
        CapturingLogger logger, bool connected, Action<string> runStep)
    {
        var subscriber = new Mock<ISubscriber>();
        subscriber.Setup(s => s.Subscribe(It.IsAny<RedisChannel>(), It.IsAny<Action<RedisChannel, RedisValue>>(), It.IsAny<CommandFlags>()))
            .Callback<RedisChannel, Action<RedisChannel, RedisValue>, CommandFlags>((channel, _, _) => runStep(channel.ToString() switch
            {
                RedisFlipMatchTracker.Channel => Tracker,
                "snipes" => Snipes,
                "beat" => Beat,
                _ => channel.ToString()
            }));

        var endpoint = new DnsEndPoint("reported-broker.invalid", 6379);
        var server = new Mock<IServer>();
        server.SetupGet(s => s.EndPoint).Returns(endpoint);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.SetupGet(m => m.IsConnected).Returns(connected);
        var asked = 0;
        multiplexer.Setup(m => m.GetSubscriber(It.IsAny<object>())).Returns(() =>
        {
            // later calls come from the startup summary
            if (Interlocked.Increment(ref asked) == 1)
                runStep(GetSubscriber);
            return subscriber.Object;
        });
        multiplexer.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Returns(() =>
        {
            runStep(Info);
            return [endpoint];
        });
        multiplexer.Setup(m => m.GetServer(It.IsAny<EndPoint>(), It.IsAny<object>())).Returns(server.Object);

        return (multiplexer, subscriber.Object, new CountingService(logger, () => runStep(Loops)));
    }

    [Test]
    public async Task AFailedStepRunsOnceAndDoesNotReplaceTheMultiplexer(
        [Values(GetSubscriber, Tracker, Snipes, Info, Beat, Loops)] string failedStep,
        [Values] Failure failure, [Values] bool connected)
    {
        Exception error = failure switch
        {
            Failure.Timeout => new RedisTimeoutException(PrivateMessage, CommandStatus.Sent),
            Failure.Connection => new RedisConnectionException(ConnectionFailureType.UnableToConnect, PrivateMessage),
            _ => new RedisServerException(PrivateMessage)
        };
        var calls = new ConcurrentQueue<string>();
        var logger = new CapturingLogger();
        var (multiplexer, subscriber, service) = MockStartup(logger, connected, step =>
        {
            calls.Enqueue(step);
            if (step == failedStep)
                throw error;
        });
        using var ownedService = service;
        var attempts = 0;
        var connector = new RedisBrokerConnector(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(multiplexer.Object);
        }, service.SubscribeConnection, logger);

        await connector.StartAsync([Entry], CancellationToken.None).WaitAsync(TestTimeout);
        await connector.Completion.WaitAsync(TestTimeout);

        var expected = failedStep == GetSubscriber ? new[] { GetSubscriber, Info, Loops } : Steps;
        calls.Should().Equal(expected);
        service.LoopSubscriber.Should().BeSameAs(failedStep == GetSubscriber ? null : subscriber);
        attempts.Should().Be(1);
        multiplexer.Verify(m => m.Dispose(), Times.Never());
        logger.Lines.Should().ContainSingle(line => line.Level == LogLevel.Error && line.Text.StartsWith("redis step"))
            .Which.Should().Be((LogLevel.Error,
                $"redis step '{failedStep}' failed, keeping the connection: {RedisErrorText.Describe(error)}", (Exception?)null));
        logger.Lines.Should().NotContain(line => line.Error != null || line.Text.Contains("configured-broker.invalid")
            || line.Text.Contains("fictional-secret") || line.Text.Contains(PrivateMessage));
    }

    [Test]
    public async Task CancellationDuringAStepPreventsLaterStepsWithoutDisposingTheMultiplexer(
        [Values(GetSubscriber, Tracker, Snipes, Info, Beat)] string stoppedStep, [Values] bool throws)
    {
        using var stop = new CancellationTokenSource();
        var calls = new ConcurrentQueue<string>();
        var logger = new CapturingLogger();
        var (multiplexer, _, service) = MockStartup(logger, connected: true, step =>
        {
            calls.Enqueue(step);
            if (step != stoppedStep)
                return;
            stop.Cancel();
            if (throws)
                throw new RedisServerException(PrivateMessage);
        });
        using var ownedService = service;
        var connector = new RedisBrokerConnector(_ => Task.FromResult(multiplexer.Object), service.SubscribeConnection, logger);

        await connector.StartAsync([Entry], stop.Token).WaitAsync(TestTimeout);
        await connector.Completion.WaitAsync(TestTimeout);

        calls.Should().Equal(Steps.Take(Array.IndexOf(Steps, stoppedStep) + 1));
        multiplexer.Verify(m => m.Dispose(), Times.Never());
        logger.Lines.Should().NotContain(line => line.Level == LogLevel.Error);
    }

    [TestCase("{}", LogLevel.Error, "No REDIS_FLIP_INSTANCES found in config, not connecting to any bfcs instances")]
    [TestCase("""{"REDIS_FLIP_INSTANCES":[]}""", LogLevel.Information, "connected to 0 flip redis instances from 0 configured")]
    public async Task ProductionWiringDistinguishesMissingAndEmptyConfiguration(string json, LogLevel level, string message)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
        var logger = new CapturingLogger();
        using var service = new ModBackgroundService(null!, config, logger, null!, null, null!, null!, null!, null!);

        await service.SubscribeToRedisSnipes(CancellationToken.None).WaitAsync(TestTimeout);

        logger.Lines.Should().ContainSingle().Which.Should().Be((level, message, (Exception?)null));
    }
}
