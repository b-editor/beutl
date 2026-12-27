using System.Text;

namespace Beutl.FFmpegIpc.Transport;

// The log of a worker process: one line on standard output per event, "[tag:level] text", which the host reads back.
internal sealed class WorkerLogWriter(string tag)
{
    private readonly object _writeLock = new();

    public void Write(string level, string message, Exception? exception)
    {
        // A failing logger must not take the worker with it.
        try
        {
            string payload = exception != null ? $"{message}\n{exception}" : message;
            string encoded = Encode(payload);
            lock (_writeLock)
            {
                Console.Out.WriteLine($"[{tag}:{level}] {encoded}");
            }
        }
        catch
        {
        }
    }

    // An event is one line, so that the host can read it back as one: backslashes and line ends are escaped.
    private static string Encode(string text)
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
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                default: builder.Append(c); break;
            }
        }

        return builder.ToString();
    }
}
