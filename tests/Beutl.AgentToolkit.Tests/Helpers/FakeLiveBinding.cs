using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Helpers;

internal sealed class FakeLiveBinding(Scene? scene, HistoryManager? history)
    : ILiveSessionBinding, ILiveElementBinding, ILiveEditorContextBinding
{
    public int InvokeCount { get; private set; }

    public bool Alive { get; set; } = true;

    public IReadOnlyList<Element> SelectedElements { get; set; } = [];

    public LiveEditorContextSnapshot EditorContextSnapshot { get; set; } = new(null, null, null, null, null, null);

    public Scene? ActiveScene { get; } = scene;

    public HistoryManager? ActiveHistory { get; } = history;

    public bool IsAlive => Alive && ActiveScene is not null && ActiveHistory is not null;

    public IReadOnlyList<Element> GetSelectedElements() => SelectedElements;

    public ValueTask<ElementAddResult> AddElementsAsync(
        Scene scene, IReadOnlyList<ElementDescription> descriptions,
        Func<Scene, Action?> captureValidation, CancellationToken cancellationToken)
        => throw new NotSupportedException("FakeLiveBinding does not add elements.");

    public LiveEditorContextSnapshot GetEditorContext() => EditorContextSnapshot;

    public void Invoke(Action action)
    {
        InvokeCount++;
        action();
    }

    public ValueTask<TResult> ExecuteHistoryMutationAsync<TResult>(
        Func<HistoryManager, bool> shouldPause,
        Func<HistoryManager, TResult> operation,
        CancellationToken cancellationToken = default,
        TimeSpan? sessionWait = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TResult result = default!;
        Invoke(() =>
        {
            HistoryManager activeHistory = ActiveHistory ?? throw new SessionUnavailableException();
            _ = shouldPause(activeHistory);
            activeHistory.FlushPendingMutations();
            result = operation(activeHistory);
        });
        return ValueTask.FromResult(result);
    }
}
