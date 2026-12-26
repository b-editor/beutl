using System.Diagnostics;
using System.Text;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>Passes what the worker writes to its standard output on to the host's log, and keeps the end of what it writes to standard error.</summary>
internal sealed class HtmlWorkerLogPump
{
    private const int TailCapacity = 4096;

    private static readonly ILogger s_logger = Log.CreateLogger("CefWorker");
    private readonly StringBuilder _tail = new();
    private readonly object _gate = new();

    public void Attach(Process process)
    {
        process.OutputDataReceived += (_, e) => Receive(e.Data, isError: false);
        process.ErrorDataReceived += (_, e) => Receive(e.Data, isError: true);
    }

    /// <summary>The last lines the worker wrote to its streams, for the message of a failure to start.</summary>
    public string GetTail()
    {
        lock (_gate)
        {
            return _tail.ToString().Trim();
        }
    }

    internal static bool TryParse(string line, out LogLevel level, out string message)
    {
        level = LogLevel.Information;
        message = line;
        if (!line.StartsWith("[cef:", StringComparison.Ordinal))
        {
            return false;
        }

        int end = line.IndexOf(']');
        if (end < 0)
        {
            return false;
        }

        level = line[5..end] switch
        {
            "Trace" => LogLevel.Trace,
            "Debug" => LogLevel.Debug,
            "Information" => LogLevel.Information,
            "Warning" => LogLevel.Warning,
            "Error" => LogLevel.Error,
            "Critical" => LogLevel.Critical,
            _ => LogLevel.Information,
        };
        message = Decode(line[(end + 1)..].TrimStart());
        return true;
    }

    private static string Decode(string text)
    {
        if (!text.Contains('\\'))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                char next = text[++i];
                builder.Append(
                    next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        _ => next,
                    }
                );
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }

    private void Receive(string? line, bool isError)
    {
        if (line is null)
        {
            return;
        }

        // A handler that throws would end the host.
        try
        {
            lock (_gate)
            {
                _tail.AppendLine(line.Length > 512 ? line[^512..] : line);
                if (_tail.Length > TailCapacity)
                {
                    _tail.Remove(0, _tail.Length - TailCapacity);
                }
            }

            if (TryParse(line, out LogLevel level, out string message))
            {
                s_logger.Log(level, "{Message}", message);
            }
            else
            {
                s_logger.Log(isError ? LogLevel.Warning : LogLevel.Debug, "{Line}", line);
            }
        }
        catch { }
    }
}
