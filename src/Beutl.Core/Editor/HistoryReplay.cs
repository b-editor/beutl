namespace Beutl.Editor;

internal static class HistoryReplay
{
    private static readonly AsyncSuppressionCounter s_unrecordedWrites = new();
    private static readonly AsyncSuppressionCounter s_replay = new();

    public static bool IsActive => IsReplaying || s_unrecordedWrites.IsSuppressed;

    // Replay restores dependent properties from the transaction. An unrecorded edit still needs to update them.
    public static bool IsReplaying => s_replay.IsSuppressed;

    public static IDisposable Enter() => s_unrecordedWrites.Enter();

    public static IDisposable EnterReplay() => s_replay.Enter();
}
