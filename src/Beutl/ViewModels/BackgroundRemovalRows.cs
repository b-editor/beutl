using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media.Mattes;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// A row of the status popup for one analysis of a background removal that runs or waits.
internal sealed class BackgroundRemovalRowViewModel(BackgroundRemovalSession session, BackgroundMatteSubject subject)
{
    public BackgroundMatteSubject Subject => subject;

    public BackgroundRemovalSession Session => session;

    public ReactivePropertySlim<string> Title { get; } = new("");

    public ReactivePropertySlim<string> Status { get; } = new("");

    public ReactivePropertySlim<bool> ShowsProgress { get; } = new();

    public ReactivePropertySlim<bool> IsIndeterminate { get; } = new();

    public ReactivePropertySlim<double> Ratio { get; } = new();

    public void Stop() => session.Stop(subject);

    public void Show(BackgroundRemovalActivity activity)
    {
        BackgroundMatteAnalysisStatus status = activity.Status;
        Title.Value = Format(StatusStrings.BackgroundRemovalRow, activity.Name);
        double ratio = status.WantedFrames > 0 ? (double)status.MadeFrames / status.WantedFrames : 0;
        Ratio.Value = ratio;
        Status.Value = status.State switch
        {
            BackgroundMatteAnalysisState.Waiting => StatusStrings.QueuedAnalysis,
            BackgroundMatteAnalysisState.Installing => GraphicsStrings.BackgroundRemoval_Downloading,
            _ when subject.IsStill => GraphicsStrings.BackgroundRemoval_Analyzing,
            _ => status.Remaining is { } remaining
                ? Format(
                    StatusStrings.AnalysisProgress, ExportFormat.Percent(ratio),
                    BackgroundRemovalPropertiesViewModel.DescribeRemaining(remaining))
                : ExportFormat.Percent(ratio),
        };
        ShowsProgress.Value = status.State == BackgroundMatteAnalysisState.Running;
        IsIndeterminate.Value = subject.IsStill;
    }

    private static string Format(string format, params object[] arguments)
        => string.Format(CultureInfo.CurrentCulture, format, arguments);
}

// Follows the analyses of the scenes that are open, for the status popup of the title bar.
internal sealed class BackgroundRemovalRows : IDisposable
{
    private readonly EditorService _editorService;
    private readonly ObservableCollection<BackgroundRemovalRowViewModel> _items = [];
    private readonly Dictionary<EditorTabItem, IDisposable> _tabs = [];
    private readonly HashSet<BackgroundRemovalSession> _sessions = [];
    private readonly ReactivePropertySlim<bool> _hasAny = new();
    private readonly ReactivePropertySlim<double?> _progress = new();
    private bool _isDisposed;

    internal BackgroundRemovalRows(EditorService editorService)
    {
        _editorService = editorService;
        Items = new(_items);
        ((INotifyCollectionChanged)editorService.TabItems).CollectionChanged += OnTabsChanged;
        ObserveTabs();
    }

    public ReadOnlyObservableCollection<BackgroundRemovalRowViewModel> Items { get; }

    public IReadOnlyReactiveProperty<bool> HasAny => _hasAny;

    // The mean of those that run, or null while none does.
    public IReadOnlyReactiveProperty<double?> Progress => _progress;

    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        ((INotifyCollectionChanged)_editorService.TabItems).CollectionChanged -= OnTabsChanged;
        foreach (IDisposable subscription in _tabs.Values)
            subscription.Dispose();
        _tabs.Clear();
        foreach (BackgroundRemovalSession session in _sessions)
            session.Changed -= OnSessionChanged;
        _sessions.Clear();
        _items.Clear();
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ObserveTabs();

    private void ObserveTabs()
    {
        foreach (EditorTabItem gone in _tabs.Keys.Where(tab => !_editorService.TabItems.Contains(tab)).ToArray())
        {
            _tabs.Remove(gone, out IDisposable? subscription);
            subscription!.Dispose();
        }

        foreach (EditorTabItem tab in _editorService.TabItems)
        {
            // An editor can take the place of another in its tab, as when the scene is opened again.
            if (!_tabs.ContainsKey(tab))
                _tabs[tab] = tab.Context.Subscribe(_ => ObserveSessions());
        }

        ObserveSessions();
    }

    private void ObserveSessions()
    {
        if (_isDisposed) return;

        BackgroundRemovalSession[] current =
        [
            .. _editorService.TabItems
                .Select(tab => (tab.Context.Value as EditViewModel)?.GetService(typeof(BackgroundRemovalSession)))
                .OfType<BackgroundRemovalSession>(),
        ];
        foreach (BackgroundRemovalSession gone in _sessions.Except(current).ToArray())
        {
            gone.Changed -= OnSessionChanged;
            _sessions.Remove(gone);
        }

        foreach (BackgroundRemovalSession added in current.Where(session => _sessions.Add(session)))
            added.Changed += OnSessionChanged;

        Show();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Show();

    // A row stays the same for as long as its analysis is listed, so that its button can be clicked while the text beside it changes.
    private void Show()
    {
        if (_isDisposed) return;

        var listed = new List<(BackgroundRemovalSession Session, BackgroundRemovalActivity Activity)>();
        // Scenes that share a file share its analysis, which is one row.
        var subjects = new HashSet<BackgroundMatteSubject>();
        foreach (BackgroundRemovalSession session in _sessions)
        {
            foreach (BackgroundRemovalActivity activity in session.GetActivities())
            {
                if (subjects.Add(activity.Subject))
                    listed.Add((session, activity));
            }
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!listed.Any(item => item.Session == _items[i].Session && item.Activity.Subject == _items[i].Subject))
                _items.RemoveAt(i);
        }

        for (int i = 0; i < listed.Count; i++)
        {
            (BackgroundRemovalSession session, BackgroundRemovalActivity activity) = listed[i];
            BackgroundRemovalRowViewModel? row = _items.FirstOrDefault(
                item => item.Session == session && item.Subject == activity.Subject);
            if (row is null)
                _items.Insert(Math.Min(i, _items.Count), row = new BackgroundRemovalRowViewModel(session, activity.Subject));
            else if (_items.IndexOf(row) is var at && at != i && i < _items.Count)
                _items.Move(at, i);
            row.Show(activity);
        }

        _hasAny.Value = _items.Count > 0;
        double[] running = [.. _items.Where(item => item.ShowsProgress.Value && !item.IsIndeterminate.Value).Select(item => item.Ratio.Value)];
        _progress.Value = running.Length > 0 ? running.Average() : null;
    }
}
