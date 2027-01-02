using System.Diagnostics;
using System.IO.Pipes;
using Beutl.CefWorker.Hosting;
using Beutl.CefWorker.Interop;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Beutl.Html;

namespace Beutl.CefWorker;

/// <summary>
/// Draws HTML pages with CEF for Beutl, in a process of its own so that a crash of the browser stays out of the editor.
/// </summary>
/// <remarks>
/// <para>
/// The program plays two parts. Started by Beutl (<c>--pipe</c>, <c>--parent</c>, <c>--cef-dir</c>) it is the browser
/// process of CEF and serves requests over a named pipe. Started by CEF with <c>--type=</c> on Windows and Linux, it is
/// one of CEF's renderer, GPU or utility processes. On macOS CEF starts the helper apps of the distribution instead.
/// </para>
/// <para>Exit codes: 0 done, 1 bad arguments, 2 CEF is not installed, 3 no connection to the host, 4 CEF did not start, 5 not the CEF the worker was built for.</para>
/// </remarks>
internal static class Program
{
    public const int ExitCefMissing = 2;
    public const int ExitNoConnection = 3;
    public const int ExitStartFailed = 4;
    public const int ExitVersionMismatch = 5;

    private static int s_exitCode;

    private static int Main(string[] args)
    {
        if (args.Any(a => a.StartsWith("--type=", StringComparison.Ordinal)))
        {
            return RunChildProcess(args);
        }

        return RunBrowserProcess(args);
    }

    // ---- the processes CEF starts, on Windows and Linux ----

    private static unsafe int RunChildProcess(string[] args)
    {
        // The browser process puts the folder on the command line of each process it starts; the variable is for trying one by hand.
        string prefix = "--" + BrowserProcessHandler.RootSwitch + "=";
        string? root = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]
            ?? Environment.GetEnvironmentVariable("BEUTL_CEF_DIR");
        if (string.IsNullOrEmpty(root))
        {
            return 1;
        }

        try
        {
            CefLibrary.Load(root);
        }
        catch (Exception ex) when (ex is FileNotFoundException or CefVersionMismatchException)
        {
            return ExitCefMissing;
        }

        void* mainArgs = PlatformArguments.CreateMainArgs(args);
        return CefLibrary.cef_execute_process(mainArgs, null, null);
    }

    // ---- the process Beutl starts ----

    private static int RunBrowserProcess(string[] args)
    {
        if (args.Contains("--no-sandbox"))
        {
            CefHost.SandboxDisabledByHost = true;
        }

        if (!TryParseArguments(args, out string? pipeName, out int parentPid, out string? cefDir, out string? selfTest))
        {
            return 1;
        }

        if (!CefLayout.IsComplete(cefDir))
        {
            WorkerLog.Error($"CEF is not installed in {cefDir}.");
            return ExitCefMissing;
        }

        try
        {
            CefLibrary.Load(cefDir);
        }
        catch (FileNotFoundException)
        {
            return ExitCefMissing;
        }
        catch (CefVersionMismatchException ex)
        {
            WorkerLog.Error(ex.Message);
            return ExitVersionMismatch;
        }

        CefHost.HostProcessId = Math.Max(parentPid, 0);
        using var shutdown = new CancellationTokenSource();
        using var stopped = new ManualResetEventSlim();
        if (parentPid > 0)
        {
            _ = Task.Run(() => MonitorParent(parentPid, shutdown, stopped));
        }

        var mainThread = new CefMainThread();
        mainThread.Post(_ => ServeAsync(mainThread, pipeName, cefDir, selfTest, shutdown.Token, stopped), null);
        mainThread.Run();
        stopped.Set();

        try
        {
            CefHost.Shutdown();
        }
        catch (Exception ex)
        {
            WorkerLog.Warning("CEF did not shut down cleanly.", ex);
        }

        return s_exitCode;
    }

    private static async void ServeAsync(
        CefMainThread mainThread, string? pipeName, string cefDir, string? selfTest, CancellationToken ct, ManualResetEventSlim stopped)
    {
        try
        {
            s_exitCode = await RunAsync(mainThread, pipeName, cefDir, selfTest, ct);
        }
        catch (Exception ex)
        {
            WorkerLog.Error("The worker stopped.", ex);
            s_exitCode = ExitStartFailed;
        }
        finally
        {
            mainThread.Stop();
            stopped.Set();
        }
    }

    private static async Task<int> RunAsync(CefMainThread mainThread, string? pipeName, string cefDir, string? selfTest, CancellationToken ct)
    {
        AppHandler app;
        try
        {
            app = CefHost.Initialize(cefDir, []);
            await app.BrowserProcess.ContextInitialized.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF did not start.", ex);
            return ExitStartFailed;
        }

        WorkerLog.Information(
            $"CEF {CefPin.Version} started; sandbox {(CefHost.Sandbox.Enabled ? "on" : "off")}"
            + (CefHost.Sandbox.Note is { Length: > 0 } note ? $" ({note})." : "."));
        if (selfTest is not null)
        {
            return await SelfTest.RunAsync(selfTest);
        }

        using var pipe = new NamedPipeClientStream(".", pipeName!, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(30000, ct);
        }
        catch (TimeoutException)
        {
            WorkerLog.Error("Could not connect to the host's pipe within 30 seconds.");
            return ExitNoConnection;
        }

        using var connection = new IpcConnection(pipe) { DiagnosticLogger = WorkerLog.Error };
        await connection.SendAsync(IpcMessage.Create(0, MessageType.HandshakeAck, new HandshakeMessage()), ct);

        var host = new WorkerHost(connection, mainThread);
        await Task.Run(() => host.RunAsync(ct), CancellationToken.None);
        return 0;
    }

    private static bool TryParseArguments(
        string[] args, out string? pipeName, out int parentPid, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? cefDir, out string? selfTest)
    {
        pipeName = null;
        parentPid = -1;
        cefDir = null;
        selfTest = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--parent" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out parentPid))
                    {
                        WorkerLog.Error($"Invalid parent PID: {args[i]}");
                        return false;
                    }

                    break;
                case "--cef-dir" when i + 1 < args.Length:
                    cefDir = args[++i];
                    break;
                case "--self-test" when i + 1 < args.Length:
                    selfTest = args[++i];
                    break;
            }
        }

        if (cefDir is null || (pipeName is null && selfTest is null))
        {
            WorkerLog.Error("Usage: Beutl.CefWorker --pipe <name> --parent <pid> --cef-dir <path>");
            return false;
        }

        return true;
    }

    private static void MonitorParent(int parentPid, CancellationTokenSource shutdown, ManualResetEventSlim stopped)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            parent.WaitForExit();
        }
        catch (ArgumentException)
        {
            // The host is already gone.
        }
        catch (Exception ex)
        {
            WorkerLog.Error($"Could not watch the host process {parentPid}.", ex);
        }

        try
        {
            shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        // Let WorkerHost.RunAsync finish CloseAllAsync on the CEF thread before stopping the loop.
        try
        {
            if (!stopped.Wait(TimeSpan.FromSeconds(5)))
            {
                CefMainThread.Current?.Stop();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
