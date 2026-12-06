using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Records log calls for tests.</summary>
public class ListLogger : ILogger
{
    public record Entry(LogLevel Level, Exception Exception, string Message);

    public List<Entry> Entries { get; } = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        => Entries.Add(new Entry(logLevel, exception, formatter(state, exception)));
}

public class ListLogger<T> : ListLogger, ILogger<T>
{
}
