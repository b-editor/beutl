namespace Beutl.Editor;

internal static class HistoryReplay
{
    private static readonly AsyncSuppressionCounter s_unrecordedWrites = new();
    private static readonly AsyncSuppressionCounter s_replay = new();
    private static readonly AsyncSuppressionCounter s_undo = new();

    public static bool IsActive => IsReplaying || s_unrecordedWrites.IsSuppressed;

    // Replay restores dependent properties from the transaction. An unrecorded edit still needs to update them.
    public static bool IsReplaying => s_replay.IsSuppressed;

    // Whether the replay takes edits back, as undo and a rollback do, and does not make them again.
    public static bool IsUndoing => s_undo.IsSuppressed;

    public static IDisposable Enter() => s_unrecordedWrites.Enter();

    public static IDisposable EnterReplay() => s_replay.Enter();

    public static IDisposable EnterUndo() => s_undo.Enter();
}
