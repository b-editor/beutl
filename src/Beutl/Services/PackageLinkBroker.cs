using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Utilities;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Services;

// Windows/Linux protocol handlers start another process. Hand its link to the first
// running instance, including while that instance is still initializing Avalonia.
// A start without a link asks that instance for a window instead (#5307).
internal sealed partial class PackageLinkBroker : IDisposable
{
    private static readonly UTF8Encoding s_encoding = new(false, true);

    // A message is a link or a window request, whose arguments can be longer than a link.
    private const int MaxMessageLength = 64 * 1024;
    private const string WindowRequestKind = "window";

    // How long a start waits for the answer to its window request. Much longer than WindowAnswerTimeout: once the application
    // has taken the request, the answer comes after the window is made, which takes a few seconds on a slow machine, and a
    // start that stopped listening would go on by itself while a window opens for it.
    private static readonly TimeSpan s_windowReplyTimeout = TimeSpan.FromSeconds(30);
    private readonly NamedPipeServerStream _pipe;
    private readonly IDisposable _instance;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Queue<string> _pending = new();
    private readonly object _gate = new();
    private readonly Task _listener;
    private Action<string>? _handler;
    private Func<WindowRequest, Task<LaunchAnswer>>? _windowHandler;
    private Func<LaunchAnswer>? _lateWindowAnswer;

    // A name whose socket does not fit in the temporary folder (#5822) is a path in a private short folder instead. The hash is
    // predictable, so that folder is the user's own and not a shared one, where another user could take the name first.
    internal static string PipeName =>
        PipeNames.Resolve(
            ResolvePipeName(
                CreatePipeName(Environment.UserName, BeutlEnvironment.GetHomeDirectoryPath(), AppContext.BaseDirectory),
                OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("FLATPAK_ID") : null,
                Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            )
        );

    // How long a window request waits for the application to answer it.
    internal TimeSpan WindowAnswerTimeout { get; set; } = TimeSpan.FromSeconds(3);

    // One name per user, Beutl home and installation, so that a start reaches only a process of the same executable on the
    // same home (#5307). A development build beside an installed Beutl, or a start with another BEUTL_HOME, has a pipe and an
    // ownership of its own, and so do its links. The application directory is compared, not the process path, which is the
    // dotnet host when Beutl runs as a dll.
    internal static string CreatePipeName(string user, string home, string application) =>
        "beutl-install-"
        + Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(user + "\n" + NormalizePath(home) + "\n" + NormalizePath(application))
            )
        )[..24];

    private static string NormalizePath(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    internal static string ResolvePipeName(string name, string? flatpakId, string? runtimeDirectory)
    {
        if (flatpakId != "net.beditor.Beutl")
            return name;

        if (string.IsNullOrEmpty(runtimeDirectory) || !Path.IsPathFullyQualified(runtimeDirectory))
            throw new IOException("Flatpak's shared runtime directory is unavailable.");

        return Path.Combine(runtimeDirectory, "app", flatpakId, name);
    }

    private PackageLinkBroker(string pipeName, IDisposable instance)
    {
        _pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        _instance = instance;
        _listener = Task.Run(ListenAsync);
    }

    public static PackageLinkBroker? TryCreate(string? pipeName = null)
    {
        IDisposable? instance = null;
        try
        {
            pipeName ??= PipeName;
            if (!OperatingSystem.IsWindows() && Path.IsPathFullyQualified(pipeName))
            {
                // Flatpak instances must share both the socket and its ownership lock.
                // Keep the lock file after closing; unlinking it could split ownership.
                Directory.CreateDirectory(Path.GetDirectoryName(pipeName)!);
                instance = File.Open(pipeName + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                instance = new Mutex(false, pipeName, out bool createdNew);
                if (!createdNew)
                {
                    instance.Dispose();
                    return null;
                }
            }
            return new PackageLinkBroker(pipeName, instance);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            instance?.Dispose();
            return null;
        }
    }

    public void SetHandler(Action<string> handler)
    {
        lock (_gate)
        {
            _handler = handler;
            while (_pending.TryDequeue(out string? uri))
                handler(uri);
        }
    }

    // Called on the listener's thread with each window request, once the application can answer them. Until then a request is
    // answered with Starting, and the start that sent it asks again. lateAnswer tells what to answer when handler has not
    // taken the request within WindowAnswerTimeout; Refused without it.
    public void SetWindowHandler(Func<WindowRequest, Task<LaunchAnswer>> handler, Func<LaunchAnswer>? lateAnswer = null)
    {
        Volatile.Write(ref _lateWindowAnswer, lateAnswer);
        Volatile.Write(ref _windowHandler, handler);
    }

    // Asks the process that owns the pipe for a window for a start with arguments. Null when it gave no answer: nothing
    // listens, it timed out, or it is a Beutl that does not know window requests and drops them.
    public static async Task<LaunchAnswer?> TryRequestWindowAsync(
        IReadOnlyList<string> arguments,
        string? pipeName = null
    )
    {
        byte[] payload = EncodeWindowRequest(arguments);
        if (payload.Length > MaxMessageLength)
            return null;

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName ?? PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            using (var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);

            if (OperatingSystem.IsWindows())
                HandOverForeground(pipe);

            using var timeout = new CancellationTokenSource(s_windowReplyTimeout);
            var answer = (LaunchAnswer)await ExchangeAsync(pipe, payload, timeout.Token).ConfigureAwait(false);
            return Enum.IsDefined(answer) ? answer : null;
        }
        catch (Exception e)
            when (e is IOException or OperationCanceledException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Windows lets a process take the foreground when the user has just started it, and not when it runs in the background.
    // The running process opens the window, so this start hands its right over to that process before it asks.
    [SupportedOSPlatform("windows")]
    private static void HandOverForeground(NamedPipeClientStream pipe)
    {
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint processId))
            AllowSetForegroundWindow(processId);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);

    private static byte[] EncodeWindowRequest(IReadOnlyList<string> arguments)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", WindowRequestKind);
            writer.WriteStartArray("arguments");
            foreach (string argument in arguments)
                writer.WriteStringValue(argument);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    // Null for anything but a window request. A link never parses as one, so the two kinds of message cannot be mistaken.
    private static WindowRequest? TryParseWindowRequest(string message)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(message);
        }
        catch (JsonException)
        {
            return null;
        }

        if (
            root is not JsonObject request
            || request["kind"] is not JsonValue kind
            || !kind.TryGetValue(out string? kindName)
            || kindName != WindowRequestKind
            || request["arguments"] is not JsonArray values
        )
        {
            return null;
        }

        var arguments = new List<string>(values.Count);
        foreach (JsonNode? value in values)
        {
            if (value is not JsonValue text || !text.TryGetValue(out string? argument))
                return null;

            arguments.Add(argument);
        }

        return new WindowRequest(arguments);
    }

    public static async Task<bool> TryForwardAsync(
        string uri,
        string? pipeName = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!BeutlLinkRequest.TryParse(uri, out _))
            return false;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName ?? PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            byte[] payload = s_encoding.GetBytes(uri);
            return await ExchangeAsync(pipe, payload, timeout.Token).ConfigureAwait(false) == 1;
        }
        catch (Exception e)
            when (e is IOException or OperationCanceledException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    // Sends one message with its length first, and reads the one-byte answer.
    private static async Task<byte> ExchangeAsync(
        NamedPipeClientStream pipe,
        byte[] payload,
        CancellationToken cancellationToken
    )
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await pipe.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        byte[] response = new byte[1];
        await pipe.ReadExactlyAsync(response, cancellationToken).ConfigureAwait(false);
        return response[0];
    }

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            bool accepted = false;
            try
            {
                await _pipe.WaitForConnectionAsync(_cancellation.Token).ConfigureAwait(false);
                accepted = true;
                string message;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    byte[] header = new byte[4];
                    await _pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (length <= 0 || length > MaxMessageLength)
                        continue;

                    byte[] payload = new byte[length];
                    await _pipe.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                    message = s_encoding.GetString(payload);
                }

                // Nothing is answered to a message that is neither, as before window requests: the sender gives up.
                byte answer;
                if (BeutlLinkRequest.TryParse(message, out _))
                {
                    if (!TryAcceptLink(message))
                        continue;

                    answer = 1;
                }
                else if (TryParseWindowRequest(message) is { } request)
                {
                    answer = (byte)await AnswerWindowRequestAsync(request).ConfigureAwait(false);
                }
                else
                {
                    continue;
                }

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await _pipe.WriteAsync(new[] { answer }, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e)
                when (e
                        is IOException
                            or OperationCanceledException
                            or DecoderFallbackException
                            or UnauthorizedAccessException
                )
            {
                // A disconnected or malformed client must not stop later activations.
            }
            finally
            {
                // A failed acknowledgement can mark the pipe Broken, making IsConnected
                // false. Disconnect must still reset that accepted connection before reuse.
                if (accepted)
                    _pipe.Disconnect();
            }
        }
    }

    private bool TryAcceptLink(string uri)
    {
        lock (_gate)
        {
            if (_handler != null)
                _handler(uri);
            else if (_pending.Count < 16)
                _pending.Enqueue(uri);
            else
                return false;
        }

        return true;
    }

    // The application decides on its UI thread, which may be busy. If it does not take the request in time, the request can no
    // longer be taken, and the start is told what lateAnswer says: a window opens only for a start that is told so.
    private async Task<LaunchAnswer> AnswerWindowRequestAsync(WindowRequest request)
    {
        if (Volatile.Read(ref _windowHandler) is not { } handler)
            return LaunchAnswer.Starting;

        Task<LaunchAnswer> answering;
        try
        {
            answering = handler(request);
        }
        catch (Exception)
        {
            return LaunchAnswer.Refused;
        }

        try
        {
            try
            {
                return await answering.WaitAsync(WindowAnswerTimeout, _cancellation.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (request.TryGiveUp())
                    return Volatile.Read(ref _lateWindowAnswer)?.Invoke() ?? LaunchAnswer.Refused;
            }

            // It was taken just in time, and is being answered.
            return await answering.WaitAsync(_cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return LaunchAnswer.Refused;
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _listener.GetAwaiter().GetResult();
        _pipe.Dispose();
        _instance.Dispose();
        _cancellation.Dispose();
    }
}

// What a running process answers to a window request. The values are the bytes on the pipe; 1 is also the
// acknowledgement of a link.
internal enum LaunchAnswer : byte
{
    // It will not open a window, as it is quitting or did not answer in time. The start goes on by itself.
    Refused = 0,

    // It opens the window, or shows the projects of the start. The start ends.
    Accepted = 1,

    // It cannot open a window before its own start has shown the first one. The start asks again.
    Starting = 2,
}

// A start of Beutl that asks the running process for a window, with its arguments, whose project files are full paths.
internal sealed class WindowRequest(IReadOnlyList<string> arguments)
{
    private const int Waiting = 0;
    private const int Taken = 1;
    private const int GivenUp = 2;
    private int _state;

    public IReadOnlyList<string> Arguments { get; } = arguments;

    // Whoever answers takes the request before acting on it. False once the broker has stopped waiting and has told the start
    // to go on by itself, so that no window opens for a start that has a window of its own.
    public bool TryTake() => Interlocked.CompareExchange(ref _state, Taken, Waiting) != GivenUp;

    internal bool TryGiveUp() => Interlocked.CompareExchange(ref _state, GivenUp, Waiting) == Waiting;
}
