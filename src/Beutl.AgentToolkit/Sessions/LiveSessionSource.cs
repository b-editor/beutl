using Beutl.AgentToolkit.Documents;
using Beutl.Editor;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Sessions;

public sealed class LiveEditingSession : IEditingSession
{
    private readonly ILiveSessionBinding _binding;

    internal ILiveElementBinding Elements
        => _binding as ILiveElementBinding ?? throw new SessionUnavailableException();

    // Best-effort counterpart of Elements for reads that degrade to an empty selection without it.
    internal ILiveElementBinding? TryElements => _binding as ILiveElementBinding;

    internal ILiveEditorContextBinding? EditorContext => _binding as ILiveEditorContextBinding;

    internal LiveEditingSession(Media.FontManager fonts, string sessionId, ILiveSessionBinding binding)
    {
        Fonts = fonts;
        Documents = new DocumentAdapter(fonts);
        SessionId = sessionId;
        _binding = binding;
    }

    public string SessionId { get; }

    // How long an edit waits for the user's gesture to end before it fails with user_editing.
    internal static TimeSpan EditSessionWait { get; set; } = TimeSpan.FromSeconds(10);

    public static LiveEditingSession Create(ILiveSessionBinding binding, Media.FontManager fonts)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!binding.IsAlive || binding.ActiveScene is null || binding.ActiveHistory is null)
            throw new SessionUnavailableException();

        return new LiveEditingSession(fonts, binding.ActiveScene.Id.Value.ToString(), binding);
    }

    public EditingSessionSource Source => EditingSessionSource.LiveEditor;

    public CoreObject Root => _binding.ActiveScene ?? throw new SessionUnavailableException();

    public HistoryManager History => _binding.ActiveHistory ?? throw new SessionUnavailableException();

    public DocumentAdapter Documents { get; }

    // The editor's fork of its project's fonts.
    public Media.FontManager Fonts { get; }

    public bool IsDirty => false;

    public bool IsAlive => _binding.IsAlive && _binding.ActiveScene is not null && _binding.ActiveHistory is not null;

    internal ILiveMediaRepairBinding? MediaRepair => _binding as ILiveMediaRepairBinding;

    internal ILiveDiskReadBinding? DiskRead => _binding as ILiveDiskReadBinding;

    // Run the liveness check on the editor's dispatcher (via the binding) instead of dereferencing
    // editor-owned Scene/History from the MCP request thread. LiveEditingSession.Invoke guards on
    // IsAlive and so cannot be used to probe liveness itself; reach the binding dispatcher directly.
    public bool ProbeIsAlive()
    {
        bool alive = false;
        _binding.Invoke(() => alive = _binding.IsAlive && _binding.ActiveScene is not null && _binding.ActiveHistory is not null);
        return alive;
    }

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        _binding.Invoke(() =>
        {
            if (!IsAlive)
            {
                throw new SessionUnavailableException();
            }

            action();
        });
    }

    public void InvokeEdit(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        _binding.InvokeEdit(
            () =>
            {
                if (!IsAlive)
                {
                    throw new SessionUnavailableException();
                }

                action();
            },
            EditSessionWait,
            cancellationToken);
    }

    internal ValueTask<TResult> ExecuteHistoryMutationAsync<TResult>(
        Func<HistoryManager, bool> shouldPause,
        Func<HistoryManager, TResult> operation,
        CancellationToken cancellationToken = default,
        bool waitForEditSession = false)
    {
        ArgumentNullException.ThrowIfNull(shouldPause);
        ArgumentNullException.ThrowIfNull(operation);

        return _binding.ExecuteHistoryMutationAsync(
            history =>
            {
                EnsureHistoryBindingIsAlive(history);
                return shouldPause(history);
            },
            history =>
            {
                EnsureHistoryBindingIsAlive(history);
                return operation(history);
            },
            cancellationToken,
            waitForEditSession ? EditSessionWait : null);
    }

    private void EnsureHistoryBindingIsAlive(HistoryManager history)
    {
        if (!_binding.IsAlive
            || _binding.ActiveScene is null
            || !ReferenceEquals(_binding.ActiveHistory, history))
        {
            throw new SessionUnavailableException();
        }
    }
}
