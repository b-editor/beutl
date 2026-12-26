using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.FFmpegWorker;

internal static class Program
{
    private static readonly CancellationTokenSource s_shutdownCts = new();

    static async Task<int> Main(string[] args)
    {
        if (!TryParseArguments(args, out string? pipeName, out int parentPid))
            return 1;

        // ロギング初期化: すべてのログを stdout に [ffmpeg:<Level>] プレフィックス付きで出力する
        Log.LoggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddProvider(new StdoutLoggerProvider());
#if DEBUG
            builder.SetMinimumLevel(LogLevel.Debug);
#else
            builder.SetMinimumLevel(LogLevel.Information);
#endif
        });

        // FFmpeg初期化
        try
        {
            FFmpegLoaderWorker.Initialize();
        }
        catch (FFmpegLibrariesNotFoundException)
        {
            // Exit code 2 tells the host to offer installation for this expected state.
            return 2;
        }
        catch (Exception ex)
        {
            WorkerLog.Error($"Failed to initialize FFmpeg: {ex.Message}", ex);
            return 4;
        }

        // 親プロセス監視（終了時はCancellationTokenでグレースフルシャットダウン）
        if (parentPid > 0)
        {
            _ = Task.Run(() => MonitorParent(parentPid));
        }

        // パイプ接続
        using var pipeClient = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        try
        {
            await pipeClient.ConnectAsync(30000);
        }
        catch (TimeoutException)
        {
            WorkerLog.Error("Failed to connect to parent process pipe within 30 seconds.");
            return 3;
        }

        using var connection = new IpcConnection(pipeClient)
        {
            // 受信ループ / Dispose 異常系の診断は WorkerLog 経由でホストに送る。
            // DroppedResponseHandler はワーカー側が多重化モードを使わないため未設定。
            DiagnosticLogger = WorkerLog.Error,
        };

        // ハンドシェイク送信（プロトコルバージョンと、読み込んだFFmpegを含む）
        await connection.SendAsync(
            Beutl.FFmpegIpc.Protocol.IpcMessage.Create(
                0,
                Beutl.FFmpegIpc.Protocol.MessageType.HandshakeAck,
                new Beutl.FFmpegIpc.Protocol.Messages.HandshakeMessage
                {
                    LibraryVersion = FFmpegLoaderWorker.Version,
                    LibraryDirectory = FFmpegLoaderWorker.LibraryDirectory,
                }
            )
        );

        // メッセージループ
        using var host = new WorkerHost(connection);
        await host.RunAsync(s_shutdownCts.Token);

        return 0;
    }

    private static bool TryParseArguments(string[] args, [NotNullWhen(true)] out string? pipeName, out int parentPid)
    {
        pipeName = null;
        parentPid = -1;

        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--pipe":
                    pipeName = args[++i];
                    break;
                case "--parent":
                    if (!int.TryParse(args[++i], out parentPid))
                    {
                        WorkerLog.Error($"Invalid parent PID: {args[i]}");
                        return false;
                    }
                    break;
            }
        }

        if (pipeName == null)
        {
            WorkerLog.Error("Usage: Beutl.FFmpegWorker --pipe <name> --parent <pid>");
            return false;
        }

        return true;
    }

    private static void MonitorParent(int parentPid)
    {
        try
        {
            var parent = Process.GetProcessById(parentPid);
            parent.WaitForExit();
        }
        catch (ArgumentException)
        {
            // 親プロセスが存在しない
        }
        catch (Exception ex)
        {
            WorkerLog.Error($"Unexpected error monitoring parent process {parentPid}: {ex.Message}", ex);
        }

        // CancellationTokenでグレースフルにシャットダウン
        try
        {
            s_shutdownCts.Cancel();
        }
        catch (ObjectDisposedException) { }
    }
}
