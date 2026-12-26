using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>CEF is not installed, so the worker that draws HTML cannot start.</summary>
public sealed class HtmlRuntimeMissingException(string message) : Exception(message);

/// <summary>The worker that draws HTML did not start, or stopped.</summary>
public class HtmlWorkerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The worker ended while it was starting, with the exit code it ended with.</summary>
internal sealed class HtmlWorkerExitedException(int exitCode, string message) : HtmlWorkerException(message)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// The process that draws HTML pages with CEF, started when something asks for it and again when it has stopped.
/// </summary>
/// <remarks>
/// It is the counterpart of <c>FFmpegWorkerProcess</c>: the same named pipe and message transport, in multiplexed mode so
/// that pages are drawn side by side. A crash of Chromium ends the worker and nothing else; the pages it held are
/// gone, and the next call that needs a worker starts a new one.
/// </remarks>
[ExcludeFromCodeCoverage(
    Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs do not install CEF."
)]
public sealed class HtmlWorkerProcess : IDisposable
{
    // The socket that Chromium makes for the lock on its profile, in a folder it names after itself in the temporary folder
    // (process_singleton_posix.cc). Where its path is longer than a socket's, Chromium logs a fatal error, and the browser process
    // neither ends nor answers. The six letters are random; the length is what matters.
    private const string ChromiumLockSocket = "org.chromium.Chromium.XXXXXX/SingletonSocket";

    private static readonly ILogger s_logger = Log.CreateLogger("CefWorker");
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_startupCooldown = TimeSpan.FromSeconds(10);
    private static readonly Lazy<HtmlWorkerProcess> s_shared = new(() => new HtmlWorkerProcess());

    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly object _gate = new();
    private readonly Func<string?> _cefRoot;
    private readonly string _baseDirectory;
    private readonly string? _hostLibrary;
    private readonly string? _hostedWorker;
    private readonly CancellationTokenSource _disposed = new();
    private Process? _process;
    private IpcConnection? _connection;
    private bool _ready;
    private int _generation;
    private int _reportedGeneration;
    private Exception? _lastStartupFailure;
    private long _retryAfter;
    private bool _bootstrapDisabled;

    /// <summary>The worker of the whole process, which the editor and the headless host draw HTML pages with.</summary>
    public static HtmlWorkerProcess Shared => s_shared.Value;

    public HtmlWorkerProcess()
        : this(CefInstallation.FindInstalledRoot, AppContext.BaseDirectory) { }

    /// <param name="hostLibrary">The DLL that CEF's bootstrap loads on Windows instead of the one next to the worker; for tests.</param>
    /// <param name="hostedWorker">The assembly that the bootstrap's DLL is told to run on Windows instead of the worker's; for tests.</param>
    internal HtmlWorkerProcess(
        Func<string?> cefRoot,
        string baseDirectory,
        string? hostLibrary = null,
        string? hostedWorker = null
    )
    {
        _cefRoot = cefRoot;
        _baseDirectory = baseDirectory;
        _hostLibrary = hostLibrary;
        _hostedWorker = hostedWorker;
    }

    /// <summary>Raised when the worker process ends without being asked to, with the generation it was.</summary>
    public event Action<int>? Crashed;

    /// <summary>Counts the starts of the worker. A page belongs to the generation it was opened in.</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>Whether the CEF that the worker runs on is there, as the next start of the worker will find it.</summary>
    internal bool IsRuntimeInstalled => _cefRoot() is not null;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return IsReadyUnderGate();
            }
        }
    }

    /// <summary>The process id of the worker, or 0 while there is none.</summary>
    public int ProcessId
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } process ? process.Id : 0;
            }
        }
    }

    /// <summary>Whether a worker is deployed in <paramref name="baseDirectory"/>.</summary>
    public static bool IsWorkerAvailable(string baseDirectory) =>
        ResolveWorkerExecutable(baseDirectory, File.Exists) is not null;

    /// <summary>
    /// Finds the worker's executable: the <c>CefWorker/</c> folder of a development build first, then the application folder itself.
    /// </summary>
    /// <remarks>
    /// An executable is required, rather than the worker's DLL under the dotnet host, because on Windows and Linux CEF starts the
    /// worker again for each of its renderer and GPU processes and on macOS the launcher's folder decides what the sandbox allows.
    /// </remarks>
    internal static string? ResolveWorkerExecutable(string baseDirectory, Func<string, bool> fileExists)
    {
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (
            string stem in new[]
            {
                Path.Combine(baseDirectory, "CefWorker", "Beutl.CefWorker"),
                Path.Combine(baseDirectory, "Beutl.CefWorker"),
            }
        )
        {
            if (
                fileExists(stem + suffix)
                && fileExists(stem + ".dll")
                && fileExists(stem + ".runtimeconfig.json")
                && fileExists(stem + ".deps.json")
            )
            {
                return stem + suffix;
            }
        }

        return null;
    }

    /// <summary>Starts the worker if it is not running, and gives the connection to it.</summary>
    /// <exception cref="HtmlRuntimeMissingException">CEF is not installed.</exception>
    /// <exception cref="HtmlWorkerException">The worker could not be started.</exception>
    public async Task<IpcConnection> EnsureStartedAsync(CancellationToken ct = default)
    {
        if (TryGetConnection() is { } existing)
        {
            return existing;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposed.Token);
        await _startLock.WaitAsync(linked.Token);
        try
        {
            if (TryGetConnection() is { } connection)
            {
                return connection;
            }

            if (_lastStartupFailure is not null && Environment.TickCount64 < _retryAfter)
            {
                throw new HtmlWorkerException(
                    $"The HTML renderer failed to start recently ({_lastStartupFailure.Message}); it is tried again shortly.",
                    _lastStartupFailure
                );
            }

            try
            {
                await StartAsync(linked.Token);
                _lastStartupFailure = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not HtmlRuntimeMissingException)
            {
                _lastStartupFailure = ex;
                _retryAfter = Environment.TickCount64 + (long)s_startupCooldown.TotalMilliseconds;
                throw;
            }

            return TryGetConnection()
                ?? throw new HtmlWorkerException("The HTML renderer stopped right after it started.");
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>
    /// Ends the worker and starts no other one before <paramref name="action"/> has ended, so that it can replace or remove the files that
    /// the worker runs from. The pages that were open are gone, as after a crash, and the next call that needs a worker starts one.
    /// </summary>
    internal async Task WhileStoppedAsync(Func<Task> action, CancellationToken ct)
    {
        await _startLock.WaitAsync(ct);
        try
        {
            RequestShutdown();
            Stop(shuttingDown: true);
            await action();
            // What failed with the files that were there says nothing about the new ones.
            _lastStartupFailure = null;
            _bootstrapDisabled = false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    private IpcConnection? TryGetConnection()
    {
        lock (_gate)
        {
            return IsReadyUnderGate() ? _connection : null;
        }
    }

    private bool IsReadyUnderGate() => _ready && _process is { HasExited: false } && _connection?.IsConnected == true;

    private async Task StartAsync(CancellationToken ct)
    {
        Stop();
        string root = _cefRoot()
            ?? throw new HtmlRuntimeMissingException("CEF is not installed, so HTML pages cannot be drawn.");
        // Versions that nothing uses are deleted after a while.
        RuntimeComponentFiles.MarkUsed(Path.Combine(root, CefComponent.MarkerName));
        string worker = ResolveWorkerExecutable(_baseDirectory, File.Exists)
            ?? throw new HtmlWorkerException(
                "The HTML renderer (Beutl.CefWorker) is not deployed next to the application."
            );

        string launcher = worker;
        string? hostedWorker = null;
        bool sandbox = true;
        if (OperatingSystem.IsMacOS())
        {
            // Chromium's sandbox lets its processes read the folder of the browser process's main bundle, which for a
            // program that is not a bundle is the folder it runs from. Started through a link inside the CEF folder,
            // the worker's bundle is that folder, which holds CEF's framework and helper apps.
            if (TryLinkLauncher(root, worker, out string? link))
            {
                launcher = link;
            }
            else
            {
                sandbox = false;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            // Chromium's sandbox on Windows is set up by CEF's bootstrap, which hosts the worker (see TryDeployBootstrap).
            string hostLibrary = _hostLibrary ?? Path.Combine(Path.GetDirectoryName(worker)!, HostLibraryName);
            if (
                !_bootstrapDisabled
                && TryDeployBootstrap(root, hostLibrary, out string? bootstrap)
                && CanLoad(Path.ChangeExtension(bootstrap, ".dll"))
            )
            {
                launcher = bootstrap;
                hostedWorker = _hostedWorker ?? Path.ChangeExtension(worker, ".dll");
            }
            else
            {
                // What kept the copies from being made, or from loading, will still be there at the next start: this process does
                // not set them up again, as it does not start the bootstrap again after one that did not start.
                _bootstrapDisabled = true;
                sandbox = false;
            }
        }

        try
        {
            await StartWorkerAsync(worker, launcher, hostedWorker, root, sandbox, ct);
        }
        catch (Exception ex)
            when (hostedWorker is not null && ex is HtmlWorkerExitedException or System.ComponentModel.Win32Exception)
        {
            // Nothing that draws a page is lost by running without the sandbox, as it ran before there was one; a system that does
            // not let the bootstrap start is not asked again by this process.
            _bootstrapDisabled = true;
            s_logger.LogWarning(
                ex,
                "The HTML renderer did not start through CEF's sandbox bootstrap; it starts without the sandbox"
            );
            await StartWorkerAsync(worker, worker, null, root, sandbox: false, ct);
        }
    }

    private async Task StartWorkerAsync(
        string worker,
        string launcher,
        string? hostedWorker,
        string root,
        bool sandbox,
        CancellationToken ct
    )
    {
        // The pipe is a socket whose path is limited, so a temporary folder that is too long for it gets a short folder of its own
        // (#5822). The worker is given the result, a name or a path, and connects with it as it is.
        string pipeName = PipeNames.ForWorker("beutl-cef-");

        // Chromium makes a socket of its own in the temporary folder, and on Linux the browser cannot start where the path of it is
        // too long, so the worker is given a short folder instead (#5822). It and what it starts make everything of theirs there,
        // the profile folder included. On macOS Chromium makes that socket in the system's folder for the user's temporary files,
        // whatever TMPDIR is, and Windows has no such socket.
        string? workerTemporaryFolder = OperatingSystem.IsLinux()
            ? PipeNames.ShortTemporaryFolderFor(ChromiumLockSocket)
            : null;
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        var logPump = new HtmlWorkerLogPump();
        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(launcher)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(worker)!,
            };
            if (workerTemporaryFolder is not null)
            {
                info.Environment["TMPDIR"] = workerTemporaryFolder;
            }

            if (hostedWorker is not null)
            {
                // The bootstrap's DLL starts this assembly in the bootstrap's own process.
                info.ArgumentList.Add("--beutl-worker=" + hostedWorker);
            }

            info.ArgumentList.Add("--pipe");
            info.ArgumentList.Add(pipeName);
            info.ArgumentList.Add("--parent");
            info.ArgumentList.Add(Environment.ProcessId.ToString());
            info.ArgumentList.Add("--cef-dir");
            info.ArgumentList.Add(root);
            if (!sandbox)
            {
                info.ArgumentList.Add("--no-sandbox");
            }

            process = Process.Start(info) ?? throw new HtmlWorkerException("The HTML renderer could not be started.");
            logPump.Attach(process);
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(s_startupTimeout);
            Task connect = server.WaitForConnectionAsync(timeout.Token);
            Task exit = process.WaitForExitAsync(timeout.Token);
            Task first = await Task.WhenAny(connect, exit);
            if (first == exit)
            {
                await exit;
                timeout.Cancel();
                ObserveFault(connect);
                int code = process.ExitCode;
                // Waits for the reads of its output to finish, so that the last lines it wrote are in the message.
                await Task.Run(() => process.WaitForExit(2000), CancellationToken.None);
                throw code switch
                {
                    2 => new HtmlRuntimeMissingException(
                        "CEF is not installed, or is incomplete, so HTML pages cannot be drawn."
                    ),
                    5 => new HtmlWorkerException(
                        "The installed CEF is not the build the renderer was made for; install it again."
                    ),
                    _ => new HtmlWorkerExitedException(
                        code,
                        $"The HTML renderer exited with code {code} while starting. {logPump.GetTail()}".Trim()
                    ),
                };
            }

            await connect;
            PipeNames.UnlinkWorkerSocket(pipeName);
            ObserveFault(exit);

            IpcConnection? created = null;
            var connection = new IpcConnection(server)
            {
                DiagnosticLogger = (message, exception) => s_logger.LogError(exception, "{Message}", message),
                DroppedResponseHandler = message => OnDroppedResponse(created!, message),
            };
            created = connection;
            IpcMessage handshake = await connection.ReceiveAsync(timeout.Token)
                ?? throw new HtmlWorkerException("The HTML renderer closed the connection while starting.");
            if (handshake.Type != MessageType.HandshakeAck)
            {
                throw new HtmlWorkerException(
                    $"The HTML renderer answered with {handshake.Type} instead of a handshake."
                );
            }

            if (
                handshake.GetPayload<HandshakeMessage>() is { } hello
                && hello.ProtocolVersion != ProtocolConstants.CurrentVersion
            )
            {
                throw new HtmlWorkerException(
                    $"The HTML renderer speaks protocol {hello.ProtocolVersion}, this application {ProtocolConstants.CurrentVersion}."
                );
            }

            connection.StartMultiplexedReceive();
            int generation;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
                _process = process;
                _connection = connection;
                _ready = true;
                generation = ++_generation;
            }

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => OnExited(generation);
            if (process.HasExited)
            {
                OnExited(generation);
            }

            s_logger.LogInformation(
                "HTML renderer started (process {Pid}, generation {Generation}, sandbox {Sandbox})",
                process.Id,
                generation,
                sandbox ? "on" : "off"
            );
        }
        catch
        {
            server.Dispose();
            if (process is not null)
            {
                KillQuietly(process);
                process.Dispose();
            }

            throw;
        }
    }

    // The exit of a process is reported by its Exited event and by the check that follows the subscription to it, which can both
    // see the same exit; the generation is told once.
    internal void OnExited(int generation)
    {
        bool current;
        lock (_gate)
        {
            current = generation == _generation && generation != _reportedGeneration;
            if (current)
            {
                _ready = false;
                _reportedGeneration = generation;
            }
        }

        if (current && !_disposed.IsCancellationRequested)
        {
            s_logger.LogWarning("The HTML renderer stopped (generation {Generation})", generation);
            Crashed?.Invoke(generation);
        }
    }

    /// <summary>Raised when a page whose open was cancelled has been closed in the worker, with its id. For tests.</summary>
    internal event Action<int>? AbandonedPageClosed;

    /// <summary>
    /// Handles an answer that nobody waits for. An open that was cancelled while the worker was loading the page still ends with the
    /// page in the worker, and its id reaches nobody who could close it, so it is closed here. A frame that was cancelled while the
    /// worker drew it (a pause stops the frames in flight) still ends, on Windows, with the handle of a texture that the worker gave
    /// this process, and no frame takes it over to close it: it is closed here, or the texture would live until the editor quits.
    /// </summary>
    internal void OnDroppedResponse(IpcConnection connection, IpcMessage message)
    {
        s_logger.LogWarning("Dropped IPC response {Id} {Type}", message.Id, message.Type);
        if (
            message.Type == MessageType.OpenHtmlPageResult
            && message.Error is null
            && message.GetPayload<HtmlOpenPageResponse>() is { PageId: > 0 } opened
        )
        {
            // This runs on the connection's receive loop, which has to go on to read the answer to the close.
            _ = CloseAbandonedPageAsync(connection, opened.PageId);
        }
        else if (
            OperatingSystem.IsWindows()
            && message.Type == MessageType.RenderHtmlFrameResult
            && message.Error is null
            && message.GetPayload<HtmlRenderFrameResponse>() is { SharedTexture.Handle: not 0 } rendered
        )
        {
            // Only Windows gives this process a handle of its own; a macOS surface is looked up by its id and holds nothing here.
            HtmlPageFrame.CloseHandle((nint)rendered.SharedTexture.Handle);
        }
    }

    private async Task CloseAbandonedPageAsync(IpcConnection connection, int pageId)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await connection.SendAndReceiveAsync(
                IpcMessage.Create(
                    connection.NextId(),
                    MessageType.CloseHtmlPage,
                    new HtmlClosePageRequest { PageId = pageId }
                ),
                limit.Token
            );
            s_logger.LogInformation("Closed page {PageId}, whose open was cancelled", pageId);
            AbandonedPageClosed?.Invoke(pageId);
        }
        catch (Exception ex)
            when (ex is IOException or OperationCanceledException or ObjectDisposedException or FFmpegWorkerException)
        {
            // The worker is gone, and the page with it.
        }
    }

    private const string HostLibraryName = "Beutl.CefWorker.Host.dll";
    private const string HostPrefix = "BeutlCefHost-";
    private static readonly TimeSpan s_staleHostAge = TimeSpan.FromMinutes(10);
    private static readonly System.Text.RegularExpressions.Regex s_hostFileName = new(
        @"^BeutlCefHost-[0-9a-f]{12}\.(exe|dll)(\.[0-9a-f]{32}\.tmp)?$"
    );

    /// <summary>
    /// Makes the executable that a worker is started through on Windows, where Chromium's sandbox is set up by CEF's bootstrap:
    /// a copy of <c>bootstrapc.exe</c> and, beside it under the same name, the DLL the bootstrap loads (<c>Beutl.CefWorker.Host.dll</c>,
    /// which starts the worker's assembly inside the bootstrap's process). The bootstrap needs <c>chrome_elf.dll</c> next to it,
    /// so both go in CEF's <c>Release</c> folder. The name carries a hash of the DLL, so that the copies of different versions of
    /// the application, which share the CEF folder, do not take each other's, and has no dot, which the bootstrap would cut at.
    /// </summary>
    /// <remarks>
    /// The bootstrap refuses a mixture of signed and unsigned files (itself, <c>chrome_elf.dll</c> and the DLL): the copies are as
    /// signed as their originals are.
    /// </remarks>
    internal static bool TryDeployBootstrap(string root, string hostLibrary, out string host)
    {
        host = string.Empty;
        string bootstrap = CefLayout.WindowsBootstrap(root);
        if (!File.Exists(bootstrap) || !File.Exists(hostLibrary))
        {
            s_logger.LogWarning(
                "CEF's sandbox bootstrap ({Bootstrap}) or its client DLL ({Library}) is missing; the renderer runs without the sandbox",
                bootstrap,
                hostLibrary
            );
            return false;
        }

        try
        {
            string release = CefLayout.ReleaseDirectory(root);
            string stem =
                HostPrefix + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(hostLibrary)).AsSpan(0, 6));
            PlaceCopy(hostLibrary, Path.Combine(release, stem + ".dll"));
            PlaceCopy(bootstrap, Path.Combine(release, stem + ".exe"));
            RemoveStaleHosts(release, stem);
            host = Path.Combine(release, stem + ".exe");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(
                ex,
                "The sandbox's bootstrap could not be placed in {Root}; the renderer runs without the sandbox",
                root
            );
            return false;
        }
    }

    // The bootstrap stops with a crash, and a report of it, when it cannot load its DLL (a file the system's policy does not allow, one
    // that is damaged): loading it here first finds that out without one.
    private static bool CanLoad(string library)
    {
        if (System.Runtime.InteropServices.NativeLibrary.TryLoad(library, out nint handle))
        {
            System.Runtime.InteropServices.NativeLibrary.Free(handle);
            return true;
        }

        s_logger.LogWarning(
            "{Library} cannot be loaded, so CEF's bootstrap could not load it either; the renderer runs without the sandbox",
            library
        );
        return false;
    }

    // The file is whole or not there, also when two editors make it at once: written beside, then moved into place. A copy that
    // is already there and the same is left alone, which a copy in use has to be. Its time says when it was last wanted.
    private static void PlaceCopy(string source, string destination)
    {
        if (SameContent(source, destination))
        {
            Touch(destination);
            return;
        }

        string temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(source, temporary);
            File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow);
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }

            // Another process placed the same file first, and is running it.
            if (!SameContent(source, destination))
            {
                throw;
            }

            Touch(destination);
        }
    }

    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is in use by a process that holds it fixed; it is in use, which is as good.
        }
    }

    private static bool SameContent(string a, string b)
    {
        try
        {
            var first = new FileInfo(a);
            var second = new FileInfo(b);
            return first.Exists
                && second.Exists
                && first.Length == second.Length
                && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The copies of an older version of the application stay in the CEF folder, and are taken away once nothing has asked for them
    // for a while: one in use cannot be removed, and one that was wanted a moment ago may be about to be started by another editor.
    private static void RemoveStaleHosts(string release, string keepStem)
    {
        foreach (string path in Directory.EnumerateFiles(release, HostPrefix + "*"))
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(keepStem, StringComparison.Ordinal) || !s_hostFileName.IsMatch(name))
            {
                continue;
            }

            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > s_staleHostAge)
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It is in use, or another process removed it first.
            }
        }
    }

    private const string LauncherPrefix = "Beutl.CefWorker.";

    /// <summary>
    /// Makes the link that the worker is started through on macOS: one per deployed worker, named after where it is, so that
    /// an app, a test run and a tool that each carry a worker share the CEF folder without taking each other's link.
    /// </summary>
    internal static bool TryLinkLauncher(string root, string worker, out string link)
    {
        string target = Path.GetFullPath(worker);
        link = Path.Combine(
            root,
            LauncherPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target)).AsSpan(0, 4))
        );
        try
        {
            RemoveStaleLaunchers(root, link);
            var existing = new FileInfo(link);
            if (
                existing.LinkTarget is { } current
                && string.Equals(Path.GetFullPath(current, root), target, StringComparison.Ordinal)
            )
            {
                return true;
            }

            if (existing.Exists || existing.LinkTarget is not null)
            {
                existing.Delete();
            }

            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(
                ex,
                "The renderer could not be linked into {Root}; its processes run without the macOS sandbox",
                root
            );
            return false;
        }
    }

    // A link whose worker is gone (the app was moved, a test folder deleted) points at nothing; links of workers that are
    // still there belong to something that may be running.
    private static void RemoveStaleLaunchers(string root, string keep)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(root, LauncherPrefix + "*"))
        {
            if (string.Equals(path, keep, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is { } target && !File.Exists(Path.GetFullPath(target, root)))
                {
                    info.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process removed it first, or it is not ours to remove.
            }
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default
        );

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Ends the worker at once, as when it does not answer. The next call that needs it starts another.</summary>
    public void Kill()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _ready = false;
        }

        if (process is not null)
        {
            KillQuietly(process);
        }
    }

    private void Stop(bool shuttingDown = false)
    {
        Process? process;
        IpcConnection? connection;
        lock (_gate)
        {
            process = _process;
            connection = _connection;
            _process = null;
            _connection = null;
            _ready = false;
        }

        if (shuttingDown && process is not null)
        {
            try
            {
                // Keep both ends of the pipe alive while the worker closes pages, shuts down CEF and removes its profile.
                process.WaitForExit(2000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        connection?.Dispose();
        if (process is not null)
        {
            KillQuietly(process);
            process.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested)
        {
            return;
        }

        _disposed.Cancel();
        RequestShutdown();
        Stop(shuttingDown: true);
    }

    private void RequestShutdown()
    {
        IpcConnection? connection;
        lock (_gate)
        {
            connection = _connection;
        }

        if (connection is not null)
        {
            try
            {
                connection.SendAsync(IpcMessage.CreateSimple(0, MessageType.Shutdown)).AsTask().Wait(2000);
            }
            catch (Exception ex) when (ex is IOException or AggregateException or ObjectDisposedException) { }
        }
    }
}
