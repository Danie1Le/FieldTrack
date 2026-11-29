using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FieldTrack.IntegrationTests;

/// <summary>Keeps every log message, its structured values and exception as text.</summary>
[ProviderAlias(Alias)]
internal sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
{
    public const string Alias = "Capture";

    public ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
        Entries.Enqueue($"{formatter(state, exception)} {string.Join(' ', values.Select(value => value.Value))} {exception}");
    }

    public void Dispose()
    {
    }
}
