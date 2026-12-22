using System.Globalization;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// The app-level panel that lists the checked output profiles of every open scene, grouped by scene, and starts or
// stops their run.
public sealed class OutputQueueViewModel : IToolWindowContext, IDisposable
{
    private readonly OutputQueueCoordinator _coordinator;
    private readonly INotificationService? _notifications;
    private readonly IDisposable _changedSubscription;
    private readonly ReactivePropertySlim<int> _checkedCount = new();
    private readonly ReactivePropertySlim<bool> _hasScenes = new();
    private bool _disposed;

    public OutputQueueViewModel(EditorService editorService)
        : this(
            editorService.OutputQueue,
            editorService.AppServices.GetService(typeof(INotificationService)) as INotificationService)
    {
    }

    internal OutputQueueViewModel(OutputQueueCoordinator coordinator, INotificationService? notifications)
    {
        _coordinator = coordinator;
        _notifications = notifications;
        IsRunning = coordinator.Run.Select(static run => run != null).ToReadOnlyReactivePropertySlim();
        CanStop = coordinator.Run.Select(static run => run != null).ToReadOnlyReactivePropertySlim();
        CanStart = _checkedCount.CombineLatest(IsRunning, static (count, running) => count > 0 && !running)
            .ToReadOnlyReactivePropertySlim();
        CanStopAfterCurrent = coordinator.Run
            .Select(static run => run?.IsStopRequested.Select(static stopping => !stopping) ?? Observable.Return(false))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        Status = coordinator.Run
            .Select(static run => run == null ? Observable.Return<string?>(null) : FollowStatus(run))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        Progress = coordinator.Run
            .Select(static run => run == null ? Observable.Return<string?>(null) : FollowProgress(run))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        StartTip = _checkedCount
            .Select(static count => string.Format(CultureInfo.CurrentCulture, Strings.OutputQueue_StartTip, count))
            .ToReadOnlyReactivePropertySlim();
        _changedSubscription = coordinator.Changed.Subscribe(_ => Rebuild());
        Rebuild();
    }

    public ToolWindowExtension Extension => OutputQueueExtension.Instance;

    public string Header => Strings.OutputQueue;

    public ReactiveCollection<OutputQueueSceneViewModel> Scenes { get; } = [];

    public IReadOnlyReactiveProperty<int> CheckedCount => _checkedCount;

    public IReadOnlyReactiveProperty<bool> HasScenes => _hasScenes;

    public ReadOnlyReactivePropertySlim<bool> IsRunning { get; }

    public ReadOnlyReactivePropertySlim<bool> CanStart { get; }

    public ReadOnlyReactivePropertySlim<bool> CanStop { get; }

    public ReadOnlyReactivePropertySlim<bool> CanStopAfterCurrent { get; }

    public ReadOnlyReactivePropertySlim<string?> Status { get; }

    public ReadOnlyReactivePropertySlim<string?> Progress { get; }

    public ReadOnlyReactivePropertySlim<string?> StartTip { get; }

    internal IReadOnlyReactiveProperty<OutputBatchRun?> Run => _coordinator.Run;

    internal OutputBatchRun? StartAllChecked()
    {
        if (_disposed)
            return null;

        return _coordinator.Start(_notifications);
    }

    internal void StopNow()
    {
        if (!_disposed)
            _coordinator.StopNow();
    }

    internal void StopAfterCurrent()
    {
        if (!_disposed)
            _coordinator.StopAfterCurrent();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _changedSubscription.Dispose();
        IsRunning.Dispose();
        CanStart.Dispose();
        CanStop.Dispose();
        CanStopAfterCurrent.Dispose();
        Status.Dispose();
        Progress.Dispose();
        StartTip.Dispose();
        _checkedCount.Dispose();
        _hasScenes.Dispose();
        Scenes.Clear();
    }

    private static IObservable<string?> FollowProgress(OutputBatchRun run)
    {
        return run.CurrentNumber.Select(number => number == 0
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{number}/{run.Count}"));
    }

    private static IObservable<string?> FollowStatus(OutputBatchRun run)
    {
        return run.CurrentNumber.CombineLatest(
            run.CurrentProfile
                .Select(static profile => profile?.Context.Name ?? Observable.Return(""))
                .Switch(),
            (number, name) => number == 0
                ? null
                : string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportingProfile, number, run.Count,
                    name));
    }

    private void Rebuild()
    {
        if (_disposed)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Rebuild);
            return;
        }

        Scenes.Clear();
        int checkedCount = 0;
        foreach (OutputQueueSceneEntry entry in _coordinator.Scenes)
        {
            var scene = new OutputQueueSceneViewModel(entry);
            checkedCount += scene.CheckedCount;
            Scenes.Add(scene);
        }

        _checkedCount.Value = checkedCount;
        _hasScenes.Value = Scenes.Count > 0;
    }
}

public sealed class OutputQueueSceneViewModel
{
    internal OutputQueueSceneViewModel(OutputQueueSceneEntry entry)
    {
        Editor = entry.Editor;
        string? name = entry.Editor.Scene.Name.Value;
        SceneName = !string.IsNullOrWhiteSpace(name)
            ? name
            : entry.Editor.Scene.Uri is { } uri
                ? Path.GetFileNameWithoutExtension(uri.LocalPath)
                : string.Empty;
        foreach (OutputProfileItem profile in OutputPickerOrder.SortProfiles(
                     entry.Service.Items.Where(static item => item.IsChecked.Value)))
        {
            Profiles.Add(new OutputQueueProfileViewModel(profile));
        }
    }

    public EditViewModel Editor { get; }

    public string SceneName { get; }

    public ReactiveCollection<OutputQueueProfileViewModel> Profiles { get; } = [];

    public int CheckedCount => Profiles.Count;

    public bool HasCheckedProfiles => Profiles.Count > 0;
}

public sealed class OutputQueueProfileViewModel
{
    internal OutputQueueProfileViewModel(OutputProfileItem profile)
    {
        Profile = profile;
        Name = profile.Context.Name.Value;
    }

    public OutputProfileItem Profile { get; }

    public string Name { get; }

    public IReadOnlyReactiveProperty<bool> IsRunning => Profile.IsRunning;
}
