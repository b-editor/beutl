using Avalonia.Threading;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.ExportNotifications;
using Beutl.Services.OtherComputers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Export;

internal enum ExportPage
{
    Export,
    Details,
    Queue,
    Result,
}

// The panel that the export button of the title bar opens, for one scene: what to export, and the queue of its exports. The
// parts of the class are the pages (here), the queue with the button, the settings, the checks before an export, the computer that
// exports, the presets and the outputs of extensions.
internal sealed partial class ExportPanelViewModel : IDisposable
{
    private static readonly TimeSpan s_editDelay = TimeSpan.FromMilliseconds(400);

    private readonly ILogger _logger = Log.CreateLogger<ExportPanelViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly IExportEditor _editor;
    // Where the scene is when that is another computer, which exports it then.
    private readonly SceneElsewhere? _elsewhere;
    private readonly Guid _sceneId;
    private readonly OutputService _service;
    private readonly OutputQueue _queue;
    private readonly INotificationService _notifications;
    private readonly SerialDisposable _edits;
    private bool _isRestored;
    private bool _isDisposed;

    public ExportPanelViewModel(IExportEditor editor)
    {
        _editor = editor;
        _elsewhere = editor.Elsewhere;
        _sceneId = editor.Scene.Id.Value;
        _notifications = editor.GetRequiredService<INotificationService>();
        _queue = new OutputQueue(editor.GetRequiredService<IOutputRunHost>(), _notifications);
        _service = _elsewhere is null ? new OutputService(editor) : new OutputService(editor, _elsewhere.QueueFile);
        _edits = new SerialDisposable().DisposeWith(_disposables);
        _draftChanges = new SerialDisposable().DisposeWith(_disposables);
        _progress = new SerialDisposable().DisposeWith(_disposables);
        _computerChanges = new SerialDisposable().DisposeWith(_disposables);
        _remote = editor.GetService<RemoteControlService>();
        _presetStore = editor.GetRequiredService<IOutputPresetStore>();
        Notifier = editor.GetService<ExportNotifier>();
        Thumbnail = new ExportThumbnail(editor);

        IsExportTab = IsOn(static page => page != ExportPage.Queue);
        IsQueueTab = IsOn(static page => page == ExportPage.Queue);
        IsExportPage = IsOn(static page => page == ExportPage.Export);
        IsDetailsPage = IsOn(static page => page == ExportPage.Details);
        IsResultPage = IsOn(static page => page == ExportPage.Result);
        HasExportFooter = IsOn(static page => page is ExportPage.Export or ExportPage.Details);
        HasQueueFooter = IsQueueTab.CombineLatest(HasActiveJobs, HasPastJobs, static (queue, active, past) => queue && (active || past))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);

        InitializeQueue();
        InitializeSettings();
        InitializePresets();
        ObserveVoices();
        Page.Skip(1).Subscribe(_ => OnPageChanged()).DisposeWith(_disposables);
        _elsewhere?.Picture.Skip(1).Subscribe(_ =>
        {
            RenewThumbnail();
            DrawJobs();
        }).DisposeWith(_disposables);
        // Once the scene is there, as its queue is read for them.
        if (SentExports?.HasExportOf(Scene.Id.Value) == true) Dispatcher.UIThread.Post(ResumeExports);

        ReadOnlyReactivePropertySlim<bool> IsOn(Func<ExportPage, bool> predicate)
            => Page.Select(predicate).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
    }

    public Scene Scene => _editor.Scene;

    // Goes up when the scene has changed, for the strip of its elements.
    public ReactivePropertySlim<int> SceneVersion { get; } = new();

    public ReactivePropertySlim<bool> IsOpen { get; } = new();

    public ReactivePropertySlim<ExportPage> Page { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> IsExportTab { get; }

    public ReadOnlyReactivePropertySlim<bool> IsQueueTab { get; }

    public ReadOnlyReactivePropertySlim<bool> IsExportPage { get; }

    public ReadOnlyReactivePropertySlim<bool> IsDetailsPage { get; }

    public ReadOnlyReactivePropertySlim<bool> IsResultPage { get; }

    public ReadOnlyReactivePropertySlim<bool> HasExportFooter { get; }

    public ReadOnlyReactivePropertySlim<bool> HasQueueFooter { get; }

    public ExportThumbnail Thumbnail { get; }

    // The page of details, while it shows.
    public ReactivePropertySlim<ExportDetailsViewModel?> Details { get; } = new();

    // While something runs, the panel opens on the queue, and after that on what came of it.
    public void Toggle()
    {
        if (IsOpen.Value) Close();
        else Open();
    }

    private void Open()
    {
        Restore();
        OpenComputers();
        if (Draft.Value is null) SelectFirstPurpose();
        else RenewName();
        UpdateExtensionPurposes();
        UpdatePresets();
        LastJob.Value = _unseen is [var only] ? only : null;
        Page.Value = ButtonState.Value switch
        {
            ExportButtonState.Idle => ExportPage.Export,
            ExportButtonState.Completed or ExportButtonState.Failed when LastJob.Value is not null => ExportPage.Result,
            _ => ExportPage.Queue,
        };
        IsOpen.Value = true;
        ShowScene();
        // The scene can be edited while the panel is open. Rx lets go of the event in a turn of its own, when the editor can have
        // closed and has no scene any more.
        Scene scene = Scene;
        _edits.Disposable = Observable.FromEventPattern(h => scene.Edited += h, h => scene.Edited -= h)
            .Select(_ => Unit.Default)
            .Merge(ChangesOf(Scene.Start)).Merge(ChangesOf(Scene.Duration)).Merge(ChangesOf(Scene.FrameSize))
            .Merge(ChangesOf(Scene.FrameRate)).Merge(ChangesOf(Scene.SampleRate)).Merge(ChangesOf(Scene.ChannelLayout))
            .Merge(FindMarkerChanges())
            .Throttle(s_editDelay)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => ShowScene());
        OnPageShown();

        static IObservable<Unit> ChangesOf<T>(IProperty<T> property) => property.GetObservable().Skip(1).Select(_ => Unit.Default);
    }

    public void Close()
    {
        if (!IsOpen.Value) return;

        CancelCheck();
        _edits.Disposable = null;
        _analysisTimer?.Stop();
        StopMeasuring();
        CloseComputers();
        // Whoever closes it is done with the entry that they looked at.
        _edited = null;
        IsOpen.Value = false;
        Thumbnail.Close();
        ForgetSeenJobs();
    }

    public void ShowExport() => Page.Value = ExportPage.Export;

    public void ShowDetails() => Page.Value = ExportPage.Details;

    public void ShowQueue() => Page.Value = ExportPage.Queue;

    // The entries of the last session are read when the panel is first opened, as reading them asks the encoders for their codecs.
    private void Restore()
    {
        if (_isRestored) return;

        _isRestored = true;
        _service.RestoreItems();
        foreach (OutputProfileItem item in _service.Items.OrderBy(item => item.Result?.At)) LearnSpeed(item);
        RestoreChapterMarkers();
        UpdateJobs();
    }

    private void ShowScene()
    {
        SceneVersion.Value++;
        FollowSceneFormat();
        ShowRange();
        FollowLength();
        UpdateThumbnail();
        Describe();
        ShowChapters();
        Check(atOnce: true);
    }

    private void OnPageChanged()
    {
        ShowDetailsOfDraft();
        if (IsOpen.Value) OnPageShown();
    }

    private void ShowDetailsOfDraft()
    {
        ExportDetailsViewModel? before = Details.Value;
        Details.Value = Page.Value == ExportPage.Details
            ? new ExportDetailsViewModel(_editor, Draft.Value, showsFrameSize: !Choices.Any(choice => choice.Custom == CustomSizeField))
            : null;
        before?.Dispose();
    }

    private void OnPageShown()
    {
        MarkJobsSeen();
        DrawJobs();
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        CancelCheck();
        _analysisTimer?.Stop();
        StopMeasuring();
        _queue.StopWaiting();
        _queue.Leave();
        _disposables.Dispose();
        if (_isRestored) SaveEntries(_service.SaveItems);
        Thumbnail.Dispose();
        Details.Value?.Dispose();
        Draft.Value?.Dispose();
        ShowExtension(null);
        _others.Dispose();
        // An export goes on when its scene closes, and what came of it is saved then.
        if (_queue.Running.Count == 0) _service.Dispose();
    }
}
