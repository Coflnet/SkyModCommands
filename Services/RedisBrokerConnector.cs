using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

#nullable enable

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Describes exceptions for logs without ever including their message, because the library
/// can put the connection string (and with it the password) into exception text.
/// </summary>
public static class RedisErrorText
{
    private const int MaxDepth = 8;

    /// <summary>Chain of exception type names, with the failure type where the library provides one</summary>
    public static string Describe(Exception error)
    {
        var parts = new List<string>();
        Collect(error, parts, 0);
        return string.Join(" -> ", parts);
    }

    private static void Collect(Exception error, List<string> parts, int depth)
    {
        parts.Add(TypeText(error));
        if (depth >= MaxDepth)
            return;
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                Collect(inner, parts, depth + 1);
            return;
        }
        if (error.InnerException != null)
            Collect(error.InnerException, parts, depth + 1);
    }

    private static string TypeText(Exception error) => error switch
    {
        RedisConnectionException c => $"{error.GetType().Name}({c.FailureType})",
        RedisTimeoutException t => $"{error.GetType().Name}({t.Commandstatus})",
        _ => error.GetType().Name
    };
}

internal sealed class RedisBrokerConnector(
    Func<ConfigurationOptions, Task<IConnectionMultiplexer>> connect,
    Action<IConnectionMultiplexer, CancellationToken> subscribe,
    ILogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<Task, TimeSpan, CancellationToken, Task>? startupWait = null)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartupLimit = TimeSpan.FromSeconds(60);

    private IConnectionMultiplexer?[] connections = [];

    internal Task Completion { get; private set; } = Task.CompletedTask;

    public async Task StartAsync(string[]? entries, CancellationToken token)
    {
        if (entries == null)
        {
            logger.LogError("No REDIS_FLIP_INSTANCES found in config, not connecting to any bfcs instances");
            return;
        }

        connections = new IConnectionMultiplexer?[entries.Length];
        var skipped = new List<int>();
        var firstPasses = new List<Task>();
        var workers = new List<Task>();
        for (var i = 0; i < entries.Length; i++)
        {
            var index = i;
            var options = Parse(entries[index]);
            if (options == null)
            {
                skipped.Add(index);
                logger.LogError("REDIS_FLIP_INSTANCES entry {index} is invalid and will be skipped", index);
                continue;
            }

            var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            firstPasses.Add(firstPass.Task);
            workers.Add(Task.Run(() => RunEntry(index, options, firstPass, token)));
        }

        Completion = Task.WhenAll(workers);
        await WaitForStartup(Task.WhenAll(firstPasses), token).ConfigureAwait(false);
        if (!token.IsCancellationRequested)
            LogSummary(skipped);
    }

    private async Task WaitForStartup(Task firstPass, CancellationToken token)
    {
        try
        {
            await (startupWait?.Invoke(firstPass, StartupLimit, token)
                ?? firstPass.WaitAsync(StartupLimit, token)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void LogSummary(List<int> skipped)
    {
        var disconnected = Enumerable.Range(0, connections.Length)
            .Except(skipped)
            .Where(index => !CanReceive(Volatile.Read(ref connections[index])))
            .ToArray();
        var configured = connections.Length;
        var connected = configured - skipped.Count - disconnected.Length;
        if (connected == configured)
        {
            logger.LogInformation("connected to {connected} flip redis instances from {configured} configured", connected, configured);
            return;
        }

        logger.LogError("connected to only {connected} flip redis instances from {configured} configured: {skipped} skipped (indexes [{skippedIndexes}]), not connected at indexes [{disconnectedIndexes}]",
            connected, configured, skipped.Count, string.Join(", ", skipped), string.Join(", ", disconnected));
    }

    /// <summary>
    /// Both the command and the subscription connection are up. This does not prove that the server
    /// confirmed the subscription, a refused one is only logged by its step.
    /// </summary>
    private static bool CanReceive(IConnectionMultiplexer? multiplexer)
    {
        try
        {
            return multiplexer?.IsConnected == true
                && multiplexer.GetSubscriber().IsConnected(RedisChannel.Literal("snipes"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static ConfigurationOptions? Parse(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return null;
        try
        {
            var options = ConfigurationOptions.Parse(entry);
            options.AbortOnConnectFail = false;
            return options.EndPoints.Count > 0 ? options : null;
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            return null;
        }
    }

    private async Task RunEntry(int index, ConfigurationOptions options, TaskCompletionSource firstPass,
        CancellationToken token)
    {
        try
        {
            var multiplexer = await CreateConnection(index, options, firstPass, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                multiplexer.Dispose();
                return;
            }

            // Keep this multiplexer: Redis replays registered subscriptions when it reconnects.
            Volatile.Write(ref connections[index], multiplexer);
            multiplexer.ConnectionFailed += (_, args) => LogConnectionEvent(index, args, restored: false);
            multiplexer.ConnectionRestored += (_, args) => LogConnectionEvent(index, args, restored: true);
            token.ThrowIfCancellationRequested();
            // Each step waits for its timeout while disconnected, startup does not need to
            if (!multiplexer.IsConnected)
                firstPass.TrySetResult();
            subscribe(multiplexer, token);
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested)
                logger.LogError("redis flip instance {index} stopped unexpectedly: {error}", index, RedisErrorText.Describe(e));
        }
        finally
        {
            firstPass.TrySetResult();
        }
    }

    private async Task<IConnectionMultiplexer> CreateConnection(int index, ConfigurationOptions options,
        TaskCompletionSource firstPass, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await connect(options).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                token.ThrowIfCancellationRequested();
                logger.LogError("Could not connect to flip redis instance {index}, retrying: {error}", index, RedisErrorText.Describe(e));
                firstPass.TrySetResult();
            }
            await (delay ?? Task.Delay)(RetryDelay, token).ConfigureAwait(false);
        }
    }

    private void LogConnectionEvent(int index, ConnectionFailedEventArgs args, bool restored)
    {
        if (args?.ConnectionType != ConnectionType.Subscription)
            return;
        try
        {
            if (restored)
                logger.LogInformation("redis flip instance {index} {type} connection restored", index, args.ConnectionType);
            else
                logger.LogWarning("redis flip instance {index} {type} connection failed", index, args.ConnectionType);
        }
        catch (Exception)
        {
            // Redis invokes this callback independently of the service.
        }
    }
}
