using System.Collections.Concurrent;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Common;

// Covers how ToolBase turns an exception into a tool error. The logger factory is set in AssemblySetUp
// so ToolErrorMapper caches a logger this fixture can observe.
[TestFixture]
[NonParallelizable]
public sealed class ToolCancellationTests
{
    private static readonly CapturingLoggerProvider s_logs = new();

    [OneTimeSetUp]
    public void AddLogProvider()
    {
        Log.LoggerFactory.AddProvider(s_logs);
    }

    [OneTimeTearDown]
    public void RemoveLogProvider()
    {
        s_logs.Dispose();
    }

    [SetUp]
    public void ClearLogs()
    {
        s_logs.Clear();
    }

    [Test]
    public void A_cancelled_tool_returns_cancelled_without_logging_an_error()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();
        using IDisposable requestScope = ToolCallCancellationContext.Begin(request.Token);
        var cancellation = new OperationCanceledException(request.Token);

        ToolResult<string> result = TestTool.Run<string>(() => throw cancellation);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.Cancelled));
            Assert.That(s_logs.For(cancellation), Is.Empty);
        });
    }

    [Test]
    public async Task A_cancelled_async_tool_returns_cancelled_without_logging_an_error()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();
        using IDisposable requestScope = ToolCallCancellationContext.Begin(request.Token);
        var cancellation = new OperationCanceledException(request.Token);

        ToolResult<string> result = await TestTool.RunAsync(() => ValueTask.FromException<string>(cancellation));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.Cancelled));
            Assert.That(s_logs.For(cancellation), Is.Empty);
        });
    }

    [Test]
    public async Task A_cancelled_image_tool_returns_cancelled_without_logging_an_error()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();
        using IDisposable requestScope = ToolCallCancellationContext.Begin(request.Token);
        var cancellation = new OperationCanceledException(request.Token);

        CallToolResult result = await TestTool.RunMcpAsync(() =>
            ValueTask.FromException<(string, ImageContentBlock?)>(cancellation)
        );

        ToolResult<string> toolResult = ToolResultReader.Read<string>(result);
        Assert.Multiple(() =>
        {
            Assert.That(toolResult.IsSuccess, Is.False);
            Assert.That(toolResult.Error!.Code, Is.EqualTo(ErrorCode.Cancelled));
            Assert.That(s_logs.For(cancellation), Is.Empty);
        });
    }

    [Test]
    public void A_cancelled_request_covers_a_linked_cancellation()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();
        using var linked = new CancellationTokenSource();
        linked.Cancel();
        using IDisposable requestScope = ToolCallCancellationContext.Begin(request.Token);
        var cancellation = new OperationCanceledException(linked.Token);

        ToolResult<string> result = TestTool.Run<string>(() => throw cancellation);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.Cancelled));
            Assert.That(s_logs.For(cancellation), Is.Empty);
        });
    }

    [Test]
    public void An_unrelated_cancellation_during_an_active_request_still_maps_to_internal_error_and_is_logged()
    {
        using var request = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        using IDisposable requestScope = ToolCallCancellationContext.Begin(request.Token);
        var cancellation = new OperationCanceledException(unrelated.Token);

        ToolResult<string> result = TestTool.Run<string>(() => throw cancellation);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error!.Code, Is.EqualTo("internal_error"));
            Assert.That(s_logs.For(cancellation), Has.Count.EqualTo(1));
            Assert.That(s_logs.For(cancellation)[0].Level, Is.EqualTo(LogLevel.Error));
        });
    }

    [Test]
    public void An_unexpected_cancellation_still_maps_to_internal_error_and_is_logged()
    {
        var cancellation = new OperationCanceledException("The operation timed out.");

        ToolResult<string> result = TestTool.Run<string>(() => throw cancellation);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error!.Code, Is.EqualTo("internal_error"));
            Assert.That(result.Error.Message, Does.Contain(nameof(OperationCanceledException)));
            Assert.That(s_logs.For(cancellation), Has.Count.EqualTo(1));
            Assert.That(s_logs.For(cancellation)[0].Level, Is.EqualTo(LogLevel.Error));
            Assert.That(s_logs.For(cancellation)[0].Message, Is.EqualTo("Unmapped tool exception."));
        });
    }

    [Test]
    public void An_unrelated_exception_still_maps_to_internal_error_and_is_logged()
    {
        var failure = new InvalidOperationException("The scene could not be read.");

        ToolResult<string> result = TestTool.Run<string>(() => throw failure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error!.Code, Is.EqualTo("internal_error"));
            Assert.That(result.Error.Message, Does.Contain(nameof(InvalidOperationException)));
            Assert.That(s_logs.For(failure), Has.Count.EqualTo(1));
            Assert.That(s_logs.For(failure)[0].Level, Is.EqualTo(LogLevel.Error));
            Assert.That(s_logs.For(failure)[0].Message, Is.EqualTo("Unmapped tool exception."));
        });
    }

    private sealed class TestTool : ToolBase
    {
        public static ToolResult<T> Run<T>(Func<T> action) => Execute(action);

        public static ValueTask<ToolResult<T>> RunAsync<T>(Func<ValueTask<T>> action) => ExecuteAsync(action);

        public static ValueTask<CallToolResult> RunMcpAsync<T>(
            Func<ValueTask<(T Value, ImageContentBlock? Image)>> action
        ) => ExecuteMcpAsync(action);
    }

    private sealed record CapturedLog(LogLevel Level, string Message, Exception? Exception);

    // Records what ToolErrorMapper logs, and only for the exception a test threw, so logs from
    // other fixtures running alongside this one cannot change the result.
    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<CapturedLog> _entries = new();
        private volatile bool _disposed;

        public IReadOnlyList<CapturedLog> For(Exception exception) =>
            [.. _entries.Where(entry => ReferenceEquals(entry.Exception, exception))];

        public void Clear() => _entries.Clear();

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(ToolErrorMapper).FullName ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_disposed && logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel))
            {
                _entries.Enqueue(new CapturedLog(logLevel, formatter(state, exception), exception));
            }
        }

        public void Dispose() => _disposed = true;
    }
}
