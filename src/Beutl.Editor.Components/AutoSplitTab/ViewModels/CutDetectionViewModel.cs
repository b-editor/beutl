using System.Collections.Immutable;
using System.Collections.Specialized;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

public sealed class CutDetectionViewModel : IAutoSplitAnalysis
{
    private readonly Scene _scene;
    private readonly Element _element;
    private readonly ImmutableHashSet<Guid>? _group;
    private readonly Element[] _targets;
    private readonly CutDetectionService _service;
    private readonly IPreviewPlayer? _player;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CompositeDisposable _subscriptions = [];
    private readonly AnalysisPreviewWindow _previewWindow;
    // Makes a progress callback's "should I still report" check and its status write atomic with
    // the final status writes, so a callback posted before the analysis ended cannot run after it.
    private readonly object _statusLock = new();
    // Incremented for each AnalyzeAsync call, so an older call's progress, result and error cannot replace a newer
    // call's state.
    private int _analysisGeneration;
    private CutDetectionResult? _result;
    private bool _stale;
    private bool _disposed;
    private bool _applying;

    public CutDetectionViewModel(Scene scene, Element element, HistoryManager history, EditorConfig configuration,
        DecoderRegistry decoders, IPreviewPlayer? player = null, CutDetectionSettings? settings = null)
    {
        _scene = scene;
        _element = element;
        _service = new CutDetectionService(history, configuration, decoders);
        _player = player;
        Settings = settings ?? new CutDetectionSettings();
        ClipRange = element.Range;
        _previewWindow = new AnalysisPreviewWindow(ClipRange.Duration);
        _group = scene.FindGroup(element.Id.Value);
        _targets = [element, .. scene.Children.Where(other => other != element && _group?.Contains(other.Id.Value) == true)];
        HasLinkedElements = scene.Groups.Any(group => group.Contains(element.Id.Value) && group.Count > 1);
        Settings.Threshold.Subscribe(_ => Recalculate()).AddTo(_subscriptions);
        Settings.MinimumMilliseconds.Subscribe(_ => Recalculate()).AddTo(_subscriptions);
        // Detection reads only the file, so just what a split of the clip and its links depends on makes a result stale.
        foreach (Element target in _targets) target.Edited += OnTargetEdited;
        scene.Children.CollectionChanged += OnChildrenChanged;
        scene.Groups.CollectionChanged += OnGroupsChanged;
        scene.FrameRate.ValueChanged += OnFrameRateChanged;
    }

    public CutDetectionSettings Settings { get; }
    public ReactivePropertySlim<bool> IsBusy { get; } = new(false);
    public ReactivePropertySlim<int> Progress { get; } = new(0);
    public ReactivePropertySlim<bool> IsProgressIndeterminate { get; } = new();
    public ReactivePropertySlim<bool> CanApply { get; } = new(false);
    public ReactivePropertySlim<string> Status { get; } = new(Strings.CutDetection_RefreshToAnalyze);
    public bool HasLinkedElements { get; }
    public TimeRange ClipRange { get; }
    public IReadOnlyList<MediaTime> Candidates { get; private set; } = [];
    public bool HasResult => _result != null;
    public bool HasFailed { get; private set; }
    public bool IsStale => _stale;
    public int FoundCount => Candidates.Count;
    public double FoundSeconds => 0;
    // The number that the field shows, and not the nearest one that a float has.
    internal double Threshold => Math.Round((double)Settings.Threshold.Value, 4);
    internal IReadOnlyList<CutFrameScore> Frames { get; private set; } = [];
    public bool CanZoomIn => _previewWindow.CanZoomIn;
    public bool CanZoomOut => _previewWindow.CanZoomOut;
    // Preview coordinates are clip-local. Zooming never changes the full-clip detection or cuts.
    public TimeRange PreviewRange => _previewWindow.Range;
    public event EventHandler? PreviewChanged;
    public CancellationToken LifetimeToken => _lifetime.Token;

    IReactiveProperty<bool> IAutoSplitAnalysis.IsBusy => IsBusy;
    IReactiveProperty<int> IAutoSplitAnalysis.Progress => Progress;
    IReactiveProperty<bool> IAutoSplitAnalysis.IsProgressIndeterminate => IsProgressIndeterminate;
    IReactiveProperty<string> IAutoSplitAnalysis.Status => Status;
    IReactiveProperty<bool> IAutoSplitAnalysis.CanApply => CanApply;

    public static bool CanAnalyze(Scene scene, Element element)
        => CutDetectionService.CanAnalyze(scene, element);

    public async Task AnalyzeAsync()
    {
        int generation;
        lock (_statusLock)
        {
            if (_disposed) return;
            generation = ++_analysisGeneration;
            IsBusy.Value = true;
            Progress.Value = 0;
            Status.Value = Strings.CutDetection_Analyzing;
        }

        CancellationToken token = _lifetime.Token;
        int completed = 0;
        bool IsCurrent()
            => !_disposed && !_stale && !token.IsCancellationRequested
               && generation == _analysisGeneration;

        try
        {
            if (_player != null) await _player.Pause();
            if (_disposed || _stale || token.IsCancellationRequested) return;
            // Progress posts to the UI context and is ignored once a scene edit has made this
            // analysis stale, a newer analysis has started, or AnalyzeAsync has completed, so a late
            // update cannot replace the final message.
            var progress = new Progress<int>(value =>
            {
                lock (_statusLock)
                {
                    if (!IsCurrent() || System.Threading.Volatile.Read(ref completed) != 0) return;
                    Progress.Value = value;
                    Status.Value = $"{Strings.CutDetection_Analyzing} {value}%";
                }
            });
            CutDetectionResult result = await _service.AnalyzeAsync(_scene, _element, token, progress);
            lock (_statusLock)
            {
                System.Threading.Volatile.Write(ref completed, 1);
                if (!IsCurrent()) return;
                SetResult(result);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_statusLock)
            {
                System.Threading.Volatile.Write(ref completed, 1);
                // A scene edit already set the stale message; an older analysis must not replace it with a failure.
                if (!IsCurrent()) return;
                HasFailed = true;
                CanApply.Value = false;
                Status.Value = string.Format(Strings.CutDetection_Failed, ex.Message);
            }
        }
        finally
        {
            lock (_statusLock)
            {
                System.Threading.Volatile.Write(ref completed, 1);
                if (!_disposed && generation == _analysisGeneration)
                    IsBusy.Value = false;
            }
        }
    }

    internal void SetResult(CutDetectionResult result)
    {
        _result = result;
        Frames = result.Frames;
        _previewWindow.Reset(Frames.Count);
        Progress.Value = 100;
        IsBusy.Value = false;
        Recalculate();
    }

    public void ZoomPreview(bool zoomIn) => ZoomPreview(zoomIn ? 2 : 0.5, 0.5);

    public void ZoomPreview(double factor, double anchor)
    {
        if (_previewWindow.Zoom(factor, anchor)) RefreshPreview();
    }

    public void ScrollPreview(double seconds)
    {
        if (_previewWindow.Scroll(seconds)) RefreshPreview();
    }

    public void PanPreview(double seconds)
    {
        if (_previewWindow.Pan(seconds)) RefreshPreview();
    }

    public void ResetPreview()
    {
        _previewWindow.Reset(Frames.Count);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        PreviewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Recalculate()
    {
        if (_stale || IsBusy.Value || _result == null || _disposed) return;
        Candidates = _result.GetCuts(Threshold, MediaTime.FromSeconds(Settings.MinimumMilliseconds.Value / 1000d));
        CanApply.Value = Candidates.Count > 0;
        Status.Value = Candidates.Count == 0 ? Strings.CutDetection_None
            : string.Format(Strings.CutDetection_Summary, Candidates.Count);
        RefreshPreview();
    }

    public Task<bool> ApplyAsync() => ApplyAsync([this]);

    public Task<bool> ApplyAsync(IReadOnlyList<IAutoSplitAnalysis> batch)
    {
        CutDetectionViewModel[] items = [.. batch.Cast<CutDetectionViewModel>()];
        return Settings.ModeIndex.Value == 1
            ? ApplyCoreAsync(items, split: false,
                token => _service.AddMarkers(_scene, [.. items.SelectMany(static item => item.Candidates)], token),
                added => added > 0 ? string.Format(Strings.CutDetection_MarkersAdded, added) : Strings.CutDetection_None)
            : ApplyCoreAsync(items, split: true,
                token => _service.ApplySplit(_scene, [.. items.Select(static item => new CutSplitRequest(item._element, item.Candidates))],
                    Settings.IncludeLinked.Value, token) ? 1 : 0,
                changes => changes > 0 ? Strings.Completed : Strings.CutDetection_Stale);
    }

    // apply returns how many changes it made. A split shows indeterminate progress; adding markers leaves it alone.
    private async Task<bool> ApplyCoreAsync(
        CutDetectionViewModel[] items, bool split, Func<CancellationToken, int> apply, Func<int, string> describe)
    {
        if (!CanApply.Value || _stale || _disposed || _applying) return false;
        _applying = true;
        IsBusy.Value = true;
        if (split)
        {
            Progress.Value = 0;
            IsProgressIndeterminate.Value = true;
        }

        Status.Value = Strings.CutDetection_Applying;
        try
        {
            if (_player != null) await _player.Pause();
            if (!CanApply.Value || _stale || _disposed) return false;
            // Another of them can have changed meanwhile, which only that one knows.
            if (items.Any(static item => item._stale))
            {
                Status.Value = Strings.CutDetection_Stale;
                return false;
            }

            int changes = apply(_lifetime.Token);
            if (_disposed) return false;
            _stale = true;
            CanApply.Value = false;
            Status.Value = describe(changes);
            return changes > 0;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (!_disposed) Status.Value = string.Format(Strings.CutDetection_Failed, ex.Message);
            return false;
        }
        finally
        {
            _applying = false;
            if (!_disposed)
            {
                IsBusy.Value = false;
                if (split) IsProgressIndeterminate.Value = false;
            }
        }
    }

    private void OnTargetEdited(object? sender, EventArgs e) => MarkStale();

    private void OnFrameRateChanged(object? sender, EventArgs e) => MarkStale();

    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_targets.Any(target => !_scene.Children.Contains(target))) MarkStale();
    }

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ImmutableHashSet<Guid>? group = _scene.FindGroup(_element.Id.Value);
        if (group is null ? _group is not null : _group is null || !group.SetEquals(_group)) MarkStale();
    }

    private void MarkStale()
    {
        lock (_statusLock)
        {
            if (_stale) return;
            _stale = true;
            CanApply.Value = false;
            Status.Value = Strings.CutDetection_Stale;
        }

        if (!_applying) _lifetime.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (Element target in _targets) target.Edited -= OnTargetEdited;
        _scene.Children.CollectionChanged -= OnChildrenChanged;
        _scene.Groups.CollectionChanged -= OnGroupsChanged;
        _scene.FrameRate.ValueChanged -= OnFrameRateChanged;
        _lifetime.Cancel();
        _subscriptions.Dispose();
        // AnalyzeAsync may still be unwinding; its captured token remains usable after disposal.
        _lifetime.Dispose();
    }
}
