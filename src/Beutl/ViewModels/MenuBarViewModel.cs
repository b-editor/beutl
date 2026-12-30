using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public sealed partial class MenuBarViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<MenuBarViewModel>();
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly IProjectVersionControlSession _versionControlSession;
    private readonly IReadOnlyReactiveProperty<EditorTabItem?> _shownTab;
    private readonly Action<CoreObject> _show;
    private readonly INotificationService? _notifications;
    private readonly Func<CancellationToken, ValueTask<IProjectFileWriteLease>> _beginProjectFileWrite;
    private readonly OtherProjectSlot? _other;
    private readonly CompositeDisposable _subscriptions = [];

    private INotificationService Notifications => _notifications ?? _editorService.AppServices.GetRequiredService<INotificationService>();

#pragma warning disable CS8618
    // The menu bar of the main window.
    internal MenuBarViewModel(
        ProjectService projectService,
        EditorService editorService,
        IProjectVersionControlSession versionControlSession)
        : this(projectService, editorService, versionControlSession, editorService.SelectedTabItem, editorService.ShowTabItem)
    {
    }

    // shownTab is the tab of the window that has the menu bar, and show brings another file or scene on screen. A save waits for
    // its turn with beginProjectFileWrite, which is the turn of the project the main window shows unless another is given, such
    // as that of the scene in a window of its own. notifications shows its messages in that window. other is where the window shows
    // a project of another computer.
    internal MenuBarViewModel(
        ProjectService projectService,
        EditorService editorService,
        IProjectVersionControlSession versionControlSession,
        IReadOnlyReactiveProperty<EditorTabItem?> shownTab,
        Action<CoreObject> show,
        Func<CancellationToken, ValueTask<IProjectFileWriteLease>>? beginProjectFileWrite = null,
        INotificationService? notifications = null,
        OtherProjectSlot? other = null)
    {
        _other = other;
        _projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
        _editorService = editorService ?? throw new ArgumentNullException(nameof(editorService));
        _versionControlSession = versionControlSession
            ?? throw new ArgumentNullException(nameof(versionControlSession));
        _shownTab = shownTab;
        _show = show;
        _beginProjectFileWrite = beginProjectFileWrite ?? _editorService.BeginProjectFileWriteAsync;
        _notifications = notifications;
        IsProjectOpened = Follow(_projectService.IsOpened);

        IObservable<EditViewModel?> selectedSceneEditor = _shownTab
            .Select(item => item?.Context.Select(context => context as EditViewModel)
                ?? Observable.Return<EditViewModel?>(null))
            .Switch();
        IObservable<bool> isSceneOpened = Follow(selectedSceneEditor.Select(editor => editor != null));
        ExportSubtitles = new AsyncReactiveCommand(Follow(selectedSceneEditor
            .Select(editor => editor?.IsEnabled.AsObservable() ?? Observable.Return(false))
            .Switch()));

        InitializeFilesCommands();
        InitializeSceneCommands(isSceneOpened);
        InitializeViewCommands(isSceneOpened);

        Undo = new AsyncReactiveCommand(IsProjectOpened)
            .WithSubscribe(OnUndo);
        Redo = new AsyncReactiveCommand(IsProjectOpened)
            .WithSubscribe(OnRedo);
    }

    public AsyncReactiveCommand Undo { get; }

    public AsyncReactiveCommand Redo { get; }

    public IReadOnlyReactiveProperty<bool> IsProjectOpened { get; }

    // Whether a command is available, until the menu bar is disposed. What decides it can outlive the window: the services are
    // those of its main window, and the tab goes back there. A command that followed them itself would keep the menu bar alive.
    private IReadOnlyReactiveProperty<bool> Follow(IObservable<bool> available)
        => available.ToReadOnlyReactivePropertySlim().AddTo(_subscriptions);

    public void Dispose() => _subscriptions.Dispose();

    private async Task OnUndo()
    {
        if (_shownTab.Value?.Context.Value is IUndoRedoEditorContext editor)
            await editor.UndoAsync();
    }

    private async Task OnRedo()
    {
        if (_shownTab.Value?.Context.Value is IUndoRedoEditorContext editor)
            await editor.RedoAsync();
    }
}
