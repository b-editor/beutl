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
        return Disposable.Create(() => Changed -= callback);
    }

    // Observes what the writers of this process change among the entries a library file keeps. Settings sync (#5087)
    // records these; what it applies is published as a change only, never as an edit.
    public static IDisposable SubscribeEdits(Action<string, PromptLibraryEdit> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Edited += callback;
        return Disposable.Create(() => Edited -= callback);
    }

    public static void PublishEdit(string storagePath, PromptLibraryEdit edit)
        => InvokeEach(Edited, callback => callback(storagePath, edit), "A prompt-library edit observer failed: {0}");

    public static void Publish(string storagePath)
        => InvokeEach(Changed, callback => callback(storagePath), "A prompt-library change observer failed: {0}");

    // Calls every observer; one that throws is traced with failure and does not stop the rest.
    private static void InvokeEach<T>(T? observers, Action<T> invoke, string failure)
        where T : Delegate
    {
        foreach (T callback in observers?.GetInvocationList().Cast<T>() ?? [])
        {
            try
            {
                invoke(callback);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(failure, ex.Message);
            }
        }
    }
}
