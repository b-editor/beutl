using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Tests.Helpers;

// Keeps what is logged, for a test to read.
internal sealed class ListLogger : ILogger
{
    private readonly List<string> _messages;

    public ListLogger()
        : this([]) { }

    internal ListLogger(List<string> messages) => _messages = messages;

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
                return [.. _messages];
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        lock (_messages)
            _messages.Add(
                $"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception.GetType().Name + ": " + exception.Message)}"
            );
    }
}

// Every logger it creates writes to the one list.
internal sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly ListLogger _logger = new();

    public IReadOnlyList<string> Messages => _logger.Messages;

    public ILogger CreateLogger(string categoryName) => _logger;

    public void Dispose() { }
}
