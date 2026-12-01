namespace Beutl.Editor.Components.AiWorkspaceTab.Services;

internal interface IPromptLibrary
{
    IReadOnlyList<PromptHistoryEntry> History { get; }

    IReadOnlyList<PromptTemplate> Templates { get; }

    PromptHistoryEntry Record(PromptTaskKind taskKind, string prompt);

    PromptTemplate SaveTemplate(string name, PromptTaskKind taskKind, string prompt);

    bool SetHistoryPinned(Guid id, bool isPinned);

    bool SetTemplatePinned(Guid id, bool isPinned);

    bool DeleteHistory(Guid id);

    bool DeleteTemplate(Guid id);

    void ClearHistory();
}

/// <summary>
/// Publishes committed prompt-library changes without making observation part of the storage
/// contract required by simple or read-only implementations.
/// </summary>
internal interface IPromptLibraryChangeSource
{
    IDisposable SubscribeChanged(Action callback);
}

internal static class PromptLibraryChangeHub
{
    private static event Action<string>? Changed;
    private static event Action<string, PromptLibraryEdit>? Edited;

    public static IDisposable Subscribe(Action<string> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Changed += callback;
        return new Subscription(() => Changed -= callback);
    }

    // Observes what the writers of this process change among the entries a library file keeps. Settings sync (#5087)
    // records these; what it applies is published as a change only, never as an edit.
    public static IDisposable SubscribeEdits(Action<string, PromptLibraryEdit> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Edited += callback;
        return new Subscription(() => Edited -= callback);
    }

    public static void PublishEdit(string storagePath, PromptLibraryEdit edit)
    {
        foreach (Action<string, PromptLibraryEdit> callback in Edited?.GetInvocationList().Cast<Action<string, PromptLibraryEdit>>()
            ?? Array.Empty<Action<string, PromptLibraryEdit>>())
        {
            try
            {
                callback(storagePath, edit);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "A prompt-library edit observer failed: {0}",
                    ex.Message);
            }
        }
    }

    public static void Publish(string storagePath)
    {
        foreach (Action<string> callback in Changed?.GetInvocationList().Cast<Action<string>>()
            ?? Array.Empty<Action<string>>())
        {
            try
            {
                callback(storagePath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "A prompt-library change observer failed: {0}",
                    ex.Message);
            }
        }
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;

        public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
    }
}
