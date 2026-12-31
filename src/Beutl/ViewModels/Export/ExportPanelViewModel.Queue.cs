using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Media;
using Beutl.Models;
using Beutl.Services;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Export;

internal enum ExportButtonState
{
    Idle,
    Running,
    Completed,
    Failed,
}

// The queue of the scene, and what the button in the title bar says of it.
internal sealed partial class ExportPanelViewModel
{
    private readonly SerialDisposable _progress;
    // What runs beside the queue: exports of other scenes, and those of agents.
    private readonly RunningOutputRows _others = new();
    // The entries that ended since the panel last showed them, and those of them that it shows now.
    private readonly List<ExportJobViewModel> _unseen = [];
    private readonly List<ExportJobViewModel> _seen = [];
    // The entry whose settings are open. The next export takes its place.
    private OutputProfileItem? _edited;

    public ReactivePropertySlim<ExportButtonState> ButtonState { get; } = new();

    public ReactivePropertySlim<string> ButtonText { get; } = new(ExportStrings.Title);

    public ReactivePropertySlim<double> ButtonRatio { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> IsIdle { get; private set; } = null!;

    public ReadOnlyReactivePropertySlim<bool> IsRunning { get; private set; } = null!;

    public ReadOnlyReactivePropertySlim<bool> IsCompleted { get; private set; } = null!;

    public ReadOnlyReactivePropertySlim<bool> IsFailed { get; private set; } = null!;

    // Those that run, wait, or were never exported.
    public CoreList<ExportJobViewModel> ActiveJobs { get; } = [];

    public CoreList<ExportJobViewModel> PastJobs { get; } = [];

    public ReadOnlyObservableCollection<RunningOutputViewModel> Others => _others.Items;

    public ReactivePropertySlim<bool> HasActiveJobs { get; } = new();

    public ReactivePropertySlim<bool> HasPastJobs { get; } = new();

    public ReactivePropertySlim<bool> HasOthers { get; } = new();

    public ReactivePropertySlim<bool> IsQueueEmpty { get; } = new();

    public ReactivePropertySlim<bool> IsQueueRunning { get; } = new();

    // How long the running entry and those behind it take.
    public ReactivePropertySlim<string> QueueText { get; } = new("");

    // Those that were never exported go first. Only when there are none, all of them are exported again.
    public ReactivePropertySlim<string> ExportAllText { get; } = new(ExportStrings.ExportAll);

    // The entry whose result shows.
    public ReactivePropertySlim<ExportJobViewModel?> LastJob { get; } = new();

    private void InitializeQueue()
    {
        IsIdle = Is(ExportButtonState.Idle);
        IsRunning = Is(ExportButtonState.Running);
        IsCompleted = Is(ExportButtonState.Completed);
        IsFailed = Is(ExportButtonState.Failed);

        _queue.Ended += OnEnded;
        _queue.Ended += CollectEnded;
        _queue.Idle += TellEnded;
        _queue.Waiting.CollectionChanged += (_, _) => UpdateJobs();
        _service.Items.CollectionChanged += (_, _) => UpdateJobs();
        _queue.Running.CollectionChanged += (_, _) => OnRunningChanged();
        // Published from background threads, and the rows take one subscription at a time.
        _editor.EditorService.RunningOutputs
            .ObserveOnUIDispatcher()
            .Subscribe(ShowOthers)
            .DisposeWith(_disposables);

        ReadOnlyReactivePropertySlim<bool> Is(ExportButtonState state)
            => ButtonState.Select(current => current == state).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
    }

    public void Export()
    {
        if (!CanExport.Value || CreateItem() is not { } item) return;

        _queue.Add([item]);
        Close();
    }

    public void AddToQueue()
    {
        if (!CanExport.Value || CreateItem() is null) return;

        RenewName();
        Page.Value = ExportPage.Queue;
    }

    public void ExportAll()
    {
        _queue.Add(HasActiveJobs.Value ? [.. ActiveJobs.Select(job => job.Item)] : _service.Items.ToArray());
    }

    public void StopAll() => _queue.StopAll();

    public void StopAfterCurrent() => _queue.StopAfterCurrent();

    // From the page of a result, to export the same in another way.
    public void ExportOtherFormat() => Page.Value = ExportPage.Export;

    // Not an overload of Export: a command binding would take this one, and pass null.
    internal void ExportEntry(OutputProfileItem item)
    {
        _queue.Add([item]);
        if (Page.Value == ExportPage.Result) Close();
    }

    // Runs an output from its own control, and completes with it.
    internal Task ExportAndWaitAsync(OutputProfileItem item)
    {
        if (!_service.Items.Contains(item)) AddItem(item, null);
        return _queue.AddAndWaitAsync(item);
    }

    // An export that failed over its folder goes on in another one.
    internal void ExportTo(OutputProfileItem item, string folder)
    {
        if (item.Context is not OutputViewModel { DestinationFile.Value: { } file } output) return;

        output.DestinationFile.Value = Path.Combine(folder, Path.GetFileName(file));
        SetFolder(folder);
        ExportEntry(item);
    }

    // Stops an entry that is exported. One that waits leaves the queue, and goes back to the history when it has one.
    internal void Stop(OutputProfileItem item)
    {
        if (!_queue.Running.Contains(item) && item.Result is null) Remove(item);
        else _queue.Remove(item);
    }

    internal void Remove(OutputProfileItem item)
    {
        _queue.Remove(item);
        if (!_service.Items.Remove(item)) return;

        SaveEntries(_service.SaveItems);
        // One that its own control had put in the queue still shows on the page.
        if (item != Extension.Value?.Item) Discard(item);
        UpdateButton();
    }

    // An output of an extension can fail to clean up, which is no reason to stop here.
    private void Discard(OutputProfileItem item)
    {
        try
        {
            item.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An output failed to clean up.");
            _notifications.ShowError(ExportStrings.Title, ex.Message);
        }
    }

    // The exports go on when their list cannot be saved, as on a disk that is full.
    private void SaveEntries(Action save)
    {
        // The stand-in for a scene of another computer is that of another scene by now, which would get the entries.
        if (_elsewhere is not null && Scene.Id.Value != _sceneId) return;

        try
        {
            save();
        }
        catch (DirectoryNotFoundException) when (_elsewhere is not null)
        {
            // What this computer keeps of another one goes with their link.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "The export queue could not be saved.");
            _notifications.ShowError(ExportStrings.Title, ex.Message);
        }
    }

    // Opens the settings of an entry in the panel.
    internal void Edit(OutputProfileItem item)
    {
        if (Draft.Value is null) SelectFirstPurpose();
        if (item.Context is OutputViewModel output) LoadState(output);
        else LoadExtension(item);
        _edited = item;
        Page.Value = ExportPage.Export;
    }

    // The entry for what the panel is set to, saved with those of the scene.
    private OutputProfileItem? CreateItem()
    {
        OutputProfileItem? item = Purpose.Value == ExportPurpose.Extension ? TakeExtensionItem() : CreateSceneItem();
        if (item is null) return null;

        AddItem(item, _edited);
        _edited = null;
        SavePurpose();
        return item;
    }

    // Takes the place of the entry that was edited for it, and of one that wrote the same file.
    private void AddItem(OutputProfileItem item, OutputProfileItem? edited)
    {
        string? file = (item.Context as IOutputDestination)?.DestinationFile;
        OutputProfileItem[] replaced =
            [.. _service.Items.Where(other => !_queue.Running.Contains(other) && (other == edited || WritesTo(other, file)))];
        if (replaced.Length > 0) _service.Items.Insert(_service.Items.IndexOf(replaced[0]), item);
        else _service.Items.Add(item);
        foreach (OutputProfileItem other in replaced)
        {
            _queue.Replace(other, item);
            Remove(other);
        }

        if (ShowsPicture.Value && item.Context is OutputViewModel && FindJob(item) is { HasPicture.Value: true } job) job.Image.Value = Thumbnail.Take();
        SaveEntries(_service.SaveItems);
    }

    private static bool WritesTo(OutputProfileItem item, string? file)
        => file is not null && (item.Context as IOutputDestination)?.DestinationFile is { } other && FilePathComparison.AreSameCanonicalPath(file, other);

    // The files that the queue still has to write. That of the entry whose settings are open is not among them, as the next export
    // takes its place.
    private HashSet<string> FindQueuedFiles() => _service.Items
        .Where(item => item != _edited && (item.Result is null || _queue.Running.Contains(item) || _queue.Waiting.Contains(item)))
        .Select(item => (item.Context as IOutputDestination)?.DestinationFile)
        .OfType<string>()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Other computers went on with exports of the scene while its queue was closed.
    private void ResumeExports()
    {
        if (_isDisposed || SentExports is not { } exports) return;

        Restore();
        bool hasEnded = false;
        foreach (OutputProfileItem item in _service.Items.ToArray())
        {
            if (item is not { Elsewhere: { } elsewhere }) continue;

            if (exports.TakeResult(elsewhere.Id) is { } result)
            {
                item.Result = result;
                hasEnded = true;
                if (FindJob(item) is { } job) _unseen.Add(job);
            }
            else if (exports.Find(elsewhere.Id) is not null)
            {
                _queue.Add([item]);
            }
        }

        UpdateJobs();
        UpdateButton();
        if (hasEnded) SaveEntries(_service.SaveItems);
    }

    private void OnEnded(OutputProfileItem item)
    {
        if (_isDisposed)
        {
            SaveEntries(_service.SaveItemsUnlessChanged);
            if (_queue.Running.Count == 0) _service.Dispose();
            return;
        }

        SaveEntries(_service.SaveItems);
        LearnSpeed(item);
        // The other computer has the files of the scene now.
        if (item.Elsewhere is not null) AskAgain();
        UpdateJobs();
        // One that was stopped needs no word, and neither does one that ended before the user's eyes.
        if (item.Result is not { End: OutputEnd.Stopped }
            && !(IsOpen.Value && Page.Value == ExportPage.Queue)
            && FindJob(item) is { } job)
            _unseen.Add(job);
        UpdateButton();
    }

    private void OnRunningChanged()
    {
        if (_queue.Running.Count > 0) Notifier?.Prepare();
        UpdateJobs();
        _progress.Disposable = new CompositeDisposable(_queue.Running.Select(item => ProgressOf(item)
            .ObserveOnUIDispatcher()
            .Subscribe(progress =>
            {
                FindJob(item)?.Show(progress);
                ShowProgress();
            })));
        UpdateButton();
    }

    private static IReadOnlyReactiveProperty<OutputProgress> ProgressOf(IRunningOutput item) => item.Progress;

    // How far those are that run now, which are made on different computers.
    private void ShowProgress()
    {
        OutputProgress[] running = [.. _queue.Running.Select(item => ProgressOf(item).Value)];
        if (running.Length == 0) return;

        double ratio = running.Average(progress => progress.Ratio ?? 0);
        ButtonRatio.Value = ratio;
        ButtonText.Value = running is [{ Elsewhere: null } only] ? ExportFormat.Progress(only) : ExportFormat.Percent(ratio);
        if (_queue.Running.FirstOrDefault(IsHere) is not { } here)
        {
            QueueText.Value = ExportStrings.KeepEditing;
        }
        else if (ProgressOf(here).Value.Remaining is { } rest)
        {
            // Those behind it take their time too.
            foreach (OutputProfileItem item in _queue.Waiting.Where(IsHere))
                if (item.Context is OutputViewModel output) rest += Estimate(output) ?? TimeSpan.Zero;
            QueueText.Value = string.Format(ExportStrings.Remaining, ExportFormat.About(ExportFormat.Time(rest)));
        }
        else if (QueueText.Value == ExportStrings.KeepEditing)
        {
            QueueText.Value = "";
        }

        static bool IsHere(OutputProfileItem item) => item.Elsewhere is null;
    }

    private void ShowOthers(ImmutableArray<IRunningOutput> outputs)
    {
        if (_isDisposed) return;

        IRunningOutput[] others = [.. outputs.Where(output => (output as OutputProfileItem)?.EditorContext != _editor && !IsOfQueue(output))];
        _others.Show(others);
        HasOthers.Value = others.Length > 0;
        IsQueueEmpty.Value = _service.Items.Count == 0 && others.Length == 0;
        UpdateButton();

        // One that another computer makes is on the list by itself.
        bool IsOfQueue(IRunningOutput output) => output.OutputId is { } id && _service.Items.Any(item => item.Elsewhere?.Id == id);
    }

    // The exports of this scene come first. What came of them stays until the panel has shown it.
    private void UpdateButton()
    {
        _unseen.RemoveAll(job => !_service.Items.Contains(job.Item));
        if (_queue.Running.Count > 0)
        {
            ButtonState.Value = ExportButtonState.Running;
            ShowProgress();
        }
        else if (_unseen.Count > 0)
        {
            _progress.Disposable = null;
            bool failed = _unseen.Any(job => job.IsFailed.Value);
            Set(failed ? ExportButtonState.Failed : ExportButtonState.Completed, failed ? ExportStrings.Failed : ExportStrings.Completed);
        }
        else if (_others.Items.Count > 0)
        {
            _progress.Disposable = _others.Items.Select(IObservable<double> (other) => other.Ratio).CombineLatest().Subscribe(ratios =>
            {
                ButtonRatio.Value = ratios.Average();
                ButtonText.Value = ExportFormat.Percent(ratios.Average());
            });
            ButtonState.Value = ExportButtonState.Running;
        }
        else
        {
            _progress.Disposable = null;
            Set(ExportButtonState.Idle, ExportStrings.Title);
        }

        void Set(ExportButtonState state, string text)
        {
            ButtonState.Value = state;
            ButtonText.Value = text;
        }
    }

    private void MarkJobsSeen()
    {
        if (Page.Value is ExportPage.Queue or ExportPage.Result) _seen.AddRange(_unseen);
    }

    private void ForgetSeenJobs()
    {
        _unseen.RemoveAll(_seen.Contains);
        _seen.Clear();
        UpdateButton();
    }

    private ExportJobViewModel? FindJob(OutputProfileItem item)
        => ActiveJobs.Concat(PastJobs).FirstOrDefault(job => job.Item == item);

    private void UpdateJobs()
    {
        if (_isDisposed) return;

        Dictionary<OutputProfileItem, ExportJobViewModel> known = ActiveJobs.Concat(PastJobs).ToDictionary(job => job.Item);
        ExportJobViewModel[] all = [.. _service.Items.Select(item => known.GetValueOrDefault(item) ?? new ExportJobViewModel(item, this))];
        foreach (ExportJobViewModel job in all)
        {
            job.Update(_queue.Running.Contains(job.Item) ? ExportJobState.Running
                : _queue.Waiting.Contains(job.Item) ? ExportJobState.Waiting
                : job.Item.Result is null ? ExportJobState.Added
                : ExportJobState.Past);
        }

        Show(ActiveJobs,
        [
            .. all.Where(job => job.State == ExportJobState.Running),
            .. _queue.Waiting.Select(item => all.FirstOrDefault(job => job.Item == item)).OfType<ExportJobViewModel>(),
            .. all.Where(job => job.State == ExportJobState.Added),
        ]);
        Show(PastJobs, [.. all.Where(job => job.State == ExportJobState.Past).OrderByDescending(job => job.Item.Result?.At)]);
        HasActiveJobs.Value = ActiveJobs.Count > 0;
        HasPastJobs.Value = PastJobs.Count > 0;
        IsQueueEmpty.Value = all.Length == 0 && _others.Items.Count == 0;
        IsQueueRunning.Value = _queue.Running.Count > 0;
        ExportAllText.Value = HasActiveJobs.Value ? ExportStrings.ExportAll : ExportStrings.ExportAllAgain;
        if (!IsQueueRunning.Value) QueueText.Value = "";
        if (IsOpen.Value) DrawJobs();
        // Those of the queue are not among the others.
        ShowOthers(_editor.EditorService.RunningOutputs.Value);
        // Whether a name is taken depends on them.
        Check();

        // The entries that stay keep their rows, so that only what is new comes in.
        static void Show(CoreList<ExportJobViewModel> shown, ExportJobViewModel[] jobs)
        {
            for (int i = shown.Count - 1; i >= 0; i--)
                if (!jobs.Contains(shown[i])) shown.RemoveAt(i);
            for (int i = 0; i < jobs.Length; i++)
            {
                int at = shown.IndexOf(jobs[i]);
                if (at < 0) shown.Insert(i, jobs[i]);
                else if (at != i) shown.Move(at, i);
            }
        }
    }

    // The entries that were read from the file have no picture until they show.
    private async void DrawJobs()
    {
        foreach (ExportJobViewModel job in ActiveJobs.Concat(PastJobs).ToArray())
        {
            if (_isDisposed || !IsOpen.Value || Page.Value is not (ExportPage.Queue or ExportPage.Result)) return;
            if (job.Image.Value is not null || job.IsDrawn || !job.HasPicture.Value || job.Item.Context is not OutputViewModel output) continue;

            job.IsDrawn = true;
            TimeRange range = output.Range.Value ?? SceneRange;
            PixelSize size = output.Controller.Value?.VideoSettings.DestinationSize.Value ?? Scene.FrameSize.Value;
            string? file = _elsewhere?.Picture.Value;
            job.Image.Value = await Thumbnail.RenderAsync(ExportPicture.GetTime(range, output.Range.Value is not null), size, output.FrameFit.Value);
            if (_isDisposed || job.Image.Value is not null) continue;

            // One that could not be drawn gets another try on the next occasion.
            job.IsDrawn = false;
            // A newer file can have come while this one was read, and the try for it passed the entry over.
            if (file != _elsewhere?.Picture.Value) DrawJobs();
        }
    }
}
