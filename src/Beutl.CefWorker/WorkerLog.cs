using Beutl.FFmpegIpc.Transport;

namespace Beutl.CefWorker;

/// <summary>
/// The worker's log: one line on standard output per event, which the host reads and passes on to its own log.
/// </summary>
internal static class WorkerLog
{
    private static readonly WorkerLogWriter s_writer = new("cef");

    public static void Information(string message, Exception? exception = null) => Write("Information", message, exception);

    public static void Warning(string message, Exception? exception = null) => Write("Warning", message, exception);

    public static void Error(string message, Exception? exception = null) => Write("Error", message, exception);

    public static void Write(string level, string message, Exception? exception) => s_writer.Write(level, message, exception);
}
