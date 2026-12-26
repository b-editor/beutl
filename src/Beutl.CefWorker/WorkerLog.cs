using System.Text;

namespace Beutl.CefWorker;

/// <summary>
/// The worker's log: one line on standard output per event, which the host reads and passes on to its own log.
/// </summary>
internal static class WorkerLog
{
    private static readonly object s_writeLock = new();

    public static void Information(string message, Exception? exception = null) =>
        Write("Information", message, exception);

    public static void Warning(string message, Exception? exception = null) => Write("Warning", message, exception);

    public static void Error(string message, Exception? exception = null) => Write("Error", message, exception);

    public static void Write(string level, string message, Exception? exception)
    {
        // A failing logger must not take the worker with it.
        try
        {
            string payload = exception != null ? $"{message}\n{exception}" : message;
            string encoded = Encode(payload);
            lock (s_writeLock)
            {
                Console.Out.WriteLine($"[cef:{level}] {encoded}");
            }
        }
        catch { }
    }

    // An event is one line, so that the host can read it back as one: backslashes and line ends are escaped.
    internal static string Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            switch (c)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }
}
