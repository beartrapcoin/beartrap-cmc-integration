using Microsoft.Extensions.Logging;

namespace BearTrap.CmcIntegration.Tests;

internal sealed class RecordingDiagnosticsLogger<T> : ILogger<T>
{
    public List<Entry> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var fields = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.ToDictionary(value => value.Key, value => value.Value)
            : new Dictionary<string, object?>();
        Entries.Add(new(logLevel, fields));
    }

    internal sealed record Entry(LogLevel Level, IReadOnlyDictionary<string, object?> Fields);
}
