using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.MediaAnalysis;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// A row of the status popup for one analysis that runs or waits.
internal sealed class MediaAnalysisRowViewModel(IMediaAnalysisSession session, object subject)
{
    public object Subject => subject;

    public IMediaAnalysisSession Session => session;

    public ReactivePropertySlim<string> Title { get; } = new("");

    public ReactivePropertySlim<string> Status { get; } = new("");

    public ReactivePropertySlim<bool> ShowsProgress { get; } = new();

    public ReactivePropertySlim<bool> IsIndeterminate { get; } = new();

    public ReactivePropertySlim<double> Ratio { get; } = new();

    public void Stop() => session.Stop(subject);

    public void Show(MediaAnalysisActivity activity)
    {
        Title.Value = activity.Title;
        double ratio = activity.Wanted > 0 ? (double)activity.Made / activity.Wanted : 0;
        Ratio.Value = ratio;
        Status.Value = activity.State switch
        {
            MediaAnalysisState.Waiting => StatusStrings.QueuedAnalysis,
            MediaAnalysisState.Installing => GraphicsStrings.BackgroundRemoval_Downloading,
            _ when activity.IsIndeterminate => GraphicsStrings.BackgroundRemoval_Analyzing,
            _ => activity.Remaining is { } remaining
                ? Format(
                    StatusStrings.AnalysisProgress, ExportFormat.Percent(ratio),
                    BackgroundRemovalPropertiesViewModel.DescribeRemaining(remaining))
                : ExportFormat.Percent(ratio),
        };
        ShowsProgress.Value = activity.State == MediaAnalysisState.Running;
        IsIndeterminate.Value = activity.IsIndeterminate;
    }

    private static string Format(string format, params object[] arguments)
        => string.Format(CultureInfo.CurrentCulture, format, arguments);
}

// Follows the analyses of the scenes that are open, for the status popup of the title bar.
internal sealed class MediaAnalysisRows : IDisposable
{
    private readonly EditorService _editorService;
    private readonly ObservableCollection<MediaAnalysisRowViewModel> _items = [];
    private readonly Dictionary<EditorTabItem, IDisposable> _tabs = [];
    private readonly HashSet<IMediaAnalysisSession> _sessions = [];
    private readonly ReactivePropertySlim<bool> _hasAny = new();
    private readonly ReactivePropertySlim<double?> _progress = new();
    private bool _isDisposed;

    internal MediaAnalysisRows(EditorService editorService)
    {
        _editorService = editorService;
        Items = new(_items);
        ((INotifyCollectionChanged)editorService.TabItems).CollectionChanged += OnTabsChanged;
        ObserveTabs();
    }

    public ReadOnlyObservableCollection<MediaAnalysisRowViewModel> Items { get; }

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
        foreach (IMediaAnalysisSession session in _sessions)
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

        IMediaAnalysisSession[] current =
        [
            .. _editorService.TabItems
                .Select(tab => tab.Context.Value)
                .OfType<EditViewModel>()
                .SelectMany(editor => editor.AnalysisSessions),
        ];
        foreach (IMediaAnalysisSession gone in _sessions.Except(current).ToArray())
        {
            gone.Changed -= OnSessionChanged;
            _sessions.Remove(gone);
        }

        foreach (IMediaAnalysisSession added in current.Where(session => _sessions.Add(session)))
            added.Changed += OnSessionChanged;

        Show();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Show();

    // A row stays the same for as long as its analysis is listed, so that its button can be clicked while the text beside it changes.
    private void Show()
    {
        if (_isDisposed) return;

        var listed = new List<(IMediaAnalysisSession Session, MediaAnalysisActivity Activity)>();
        // Scenes that share a file share its analysis, which is one row.
        var subjects = new HashSet<object>();
        foreach (IMediaAnalysisSession session in _sessions)
        {
            foreach (MediaAnalysisActivity activity in session.GetActivities())
            {
                if (subjects.Add(activity.Subject))
                    listed.Add((session, activity));
            }
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!listed.Any(item => item.Session == _items[i].Session && item.Activity.Subject.Equals(_items[i].Subject)))
                _items.RemoveAt(i);
        }

        for (int i = 0; i < listed.Count; i++)
        {
            (IMediaAnalysisSession session, MediaAnalysisActivity activity) = listed[i];
            MediaAnalysisRowViewModel? row = _items.FirstOrDefault(
                item => item.Session == session && item.Subject.Equals(activity.Subject));
            if (row is null)
                _items.Insert(Math.Min(i, _items.Count), row = new MediaAnalysisRowViewModel(session, activity.Subject));
            else if (_items.IndexOf(row) is var at && at != i && i < _items.Count)
                _items.Move(at, i);
            row.Show(activity);
        }

        _hasAny.Value = _items.Count > 0;
        double[] running = [.. _items.Where(item => item.ShowsProgress.Value && !item.IsIndeterminate.Value).Select(item => item.Ratio.Value)];
        _progress.Value = running.Length > 0 ? running.Average() : null;
    }
}
