using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegWorker;

internal static class WorkerLog
{
    private static readonly WorkerLogWriter s_writer = new("ffmpeg");

    public static void Information(string message, Exception? exception = null)
        => Write("Information", message, exception);

    public static void Warning(string message, Exception? exception = null)
        => Write("Warning", message, exception);

    public static void Error(string message, Exception? exception = null)
        => Write("Error", message, exception);

    // ダッシュボードで1イベントとして表示できるよう、複数行はエスケープして1行で送る。
    // ホスト側 (FFmpegWorkerLogPump) でデコードする。
    public static void Write(string level, string message, Exception? exception)
        => s_writer.Write(level, message, exception);
}
