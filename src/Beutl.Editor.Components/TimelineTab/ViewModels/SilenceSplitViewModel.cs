using Beutl.Configuration;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed class SilenceSplitViewModel : IAnalysisPreview
{
    private readonly Scene _scene;
    private readonly Beutl.Media.FontManager _fonts;
    private readonly DecoderRegistry _decoders;
    private readonly Element _element;
    private readonly SilenceSplitService _service;
    private readonly IPreviewPlayer? _player;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly System.Reactive.Disposables.CompositeDisposable _subscriptions = [];
    private readonly HashSet<Scene> _observedScenes = [];
    private readonly AnalysisPreviewWindow _previewWindow;
    private WaveformChunk[] _chunks = [];
    private bool _stale;
    private bool _disposed;
    private bool _applying;

    public SilenceSplitViewModel(
        Beutl.Media.FontManager fonts,
        Scene scene,
        Element element,
        HistoryManager history,
        EditorConfig configuration,
        DecoderRegistry decoders,
        IPreviewPlayer? player = null
    )
    {
        _fonts = fonts;
        _decoders = decoders;
        _scene = scene;
        _element = element;
        _service = new SilenceSplitService(history, configuration, decoders, player);
        _player = player;
        ClipRange = element.Range;
        _previewWindow = new AnalysisPreviewWindow(ClipRange.Duration);
        HasLinkedElements = scene.Groups.Any(g => g.Contains(element.Id.Value) && g.Count > 1);
        ThresholdDb.Subscribe(_ => Recalculate()).AddTo(_subscriptions);
        MinimumMilliseconds.Subscribe(_ => Recalculate()).AddTo(_subscriptions);
        PaddingMilliseconds.Subscribe(_ => Recalculate()).AddTo(_subscriptions);
        ObserveScene(scene);
    }

    public ReactivePropertySlim<decimal?> ThresholdDb { get; } = new(-40);
    public ReactivePropertySlim<decimal?> MinimumMilliseconds { get; } = new(300);
    public ReactivePropertySlim<decimal?> PaddingMilliseconds { get; } = new(100);
    public ReactivePropertySlim<int> ModeIndex { get; } = new(0);
    public ReactivePropertySlim<bool> IncludeLinked { get; } = new(true);
    public ReactivePropertySlim<bool> IsBusy { get; } = new(false);
    public ReactivePropertySlim<int> Progress { get; } = new(0);
    public ReactivePropertySlim<bool> IsProgressIndeterminate { get; } = new();
    public ReactivePropertySlim<bool> CanApply { get; } = new(false);
    public ReactivePropertySlim<string> Status { get; } = new(Strings.SilenceSplit_RefreshToAnalyze);
    public bool HasLinkedElements { get; }
    public TimeRange ClipRange { get; }
    public IReadOnlyList<TimeRange> Ranges { get; private set; } = [];
    public IReadOnlyList<WaveformChunk> PreviewChunks { get; private set; } = [];
    public bool CanZoomIn => _previewWindow.CanZoomIn;
    public bool CanZoomOut => _previewWindow.CanZoomOut;

    // Preview coordinates are clip-local. Zooming never changes the full-clip detection or cuts.
    public TimeRange PreviewRange => _previewWindow.Range;
    public event EventHandler? PreviewChanged;
    public CancellationToken LifetimeToken => _lifetime.Token;

    // The concrete properties stay ReactivePropertySlim for the XAML and the tests; the tab and
    // the view see the shared interface instead.
    IReactiveProperty<bool> IAnalysisPreview.IsBusy => IsBusy;
    IReactiveProperty<int> IAnalysisPreview.Progress => Progress;
    IReactiveProperty<bool> IAnalysisPreview.IsProgressIndeterminate => IsProgressIndeterminate;
    IReactiveProperty<string> IAnalysisPreview.Status => Status;

    public static bool CanAnalyze(Scene scene, Element element) =>
        scene.Children.Contains(element)
        && !scene.IsElementLocked(element)
        && SilenceWaveform.HasAnalyzableAudio(element);

    public async Task AnalyzeAsync()
    {
        IsBusy.Value = true;
        Status.Value = Strings.SilenceSplit_Analyzing;
        var ct = _lifetime.Token;
        try
        {
            TaskScheduler owner = SynchronizationContext.Current is null
                ? TaskScheduler.Current
                : TaskScheduler.FromCurrentSynchronizationContext();
            int count = SilenceWaveform.GetChunkCount(ClipRange.Duration);
            // Unknown chunks retain NaN; an absent source/read failure must never delete a clip.
            var chunks = Enumerable.Range(0, count).Select(i => new WaveformChunk(i, float.NaN, float.NaN)).ToArray();
            await ReadChunksAsync();
            ct.ThrowIfCancellationRequested();
            SetWaveform(chunks);

            async Task ReadChunksAsync()
            {
                int reported = 0;
                // Keep the million-bin enumeration off the UI context. Only percentage changes
                // return to its scheduler, and are awaited so none can arrive after completion.
                await foreach (
                    WaveformChunk chunk in SilenceWaveform
                        .GetChunksAsync(_fonts, _scene, _element, count, ct, ObserveScene, _decoders)
                        .ConfigureAwait(false)
                )
                {
                    chunks[chunk.Index] = chunk;
                    int progress = (int)((long)(chunk.Index + 1) * 100 / count);
                    if (progress <= reported)
                        continue;
                    reported = progress;
                    await Task
                        .Factory.StartNew(
                            () =>
                            {
                                if (_disposed)
                                    return;
                                Progress.Value = progress;
                                if (!_stale)
                                    Status.Value = $"{Strings.SilenceSplit_Analyzing} {progress}%";
                            },
                            ct,
                            TaskCreationOptions.DenyChildAttach,
                            owner
                        )
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed)
                IsBusy.Value = false;
        }
        catch (Exception ex)
        {
            IsBusy.Value = false;
            CanApply.Value = false;
            Status.Value = string.Format(Strings.SilenceSplit_Failed, ex.Message);
        }
    }

    internal void SetWaveform(WaveformChunk[] chunks)
    {
        _chunks = chunks;
        _previewWindow.Reset(chunks.Length);
        BuildPreview();
        Progress.Value = 100;
        IsBusy.Value = false;
        Recalculate();
    }

    public void ZoomPreview(bool zoomIn) => ZoomPreview(zoomIn ? 2 : 0.5, 0.5);

    public void ZoomPreview(double factor, double anchor)
    {
        if (_previewWindow.Zoom(factor, anchor))
            RefreshPreview();
    }

    public void ScrollPreview(double seconds)
    {
        if (_previewWindow.Scroll(seconds))
            RefreshPreview();
    }

    public void PanPreview(double seconds)
    {
        if (_previewWindow.Pan(seconds))
            RefreshPreview();
    }

    public void ResetPreview()
    {
        _previewWindow.Reset(_chunks.Length);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        BuildPreview();
        PreviewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BuildPreview()
    {
        // Only the visible window is reduced, with bounded drawing cost at every zoom level.
        int windowStart = _previewWindow.Start;
        int windowCount = _previewWindow.Count;
        int count = Math.Min(windowCount, 1200);
        var preview = new WaveformChunk[count];
        for (int i = 0; i < count; i++)
        {
            float min = 0,
                max = 0;
            int start = windowStart + (int)((long)i * windowCount / count);
            int end = windowStart + (int)((long)(i + 1) * windowCount / count);
            for (int j = start; j < end; j++)
            {
                if (!float.IsFinite(_chunks[j].MinValue) || !float.IsFinite(_chunks[j].MaxValue))
                    continue;
                min = Math.Min(min, _chunks[j].MinValue);
                max = Math.Max(max, _chunks[j].MaxValue);
            }
            preview[i] = new(i, min, max);
        }
        PreviewChunks = preview;
    }

    private void Recalculate()
    {
        if (_stale || IsBusy.Value || _chunks.Length == 0)
            return;
        bool valid =
            ThresholdDb.Value is >= -120 and <= 0
            && MinimumMilliseconds.Value is > 0
            && PaddingMilliseconds.Value is >= 0;
        Ranges = valid
            ? SilenceSplitService.Plan(
                _scene,
                _element,
                SilenceDetector.Detect(
                    _chunks,
                    ClipRange.Duration,
                    (double)ThresholdDb.Value.GetValueOrDefault(),
                    MediaTime.FromSeconds((double)MinimumMilliseconds.Value.GetValueOrDefault() / 1000),
                    MediaTime.FromSeconds((double)PaddingMilliseconds.Value.GetValueOrDefault() / 1000)
                )
            )
            : [];
        CanApply.Value = valid && Ranges.Count > 0;
        Status.Value = !valid
            ? Strings.SilenceSplit_InvalidParameters
            : string.Format(Strings.SilenceSplit_Summary, Ranges.Count, Ranges.Sum(r => r.Duration.ToSeconds()));
        PreviewChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> ApplyAsync()
    {
        if (!CanApply.Value || _stale || _disposed || _applying)
            return false;
        _applying = true;
        IsBusy.Value = true;
        Progress.Value = 0;
        IsProgressIndeterminate.Value = true;
        Status.Value = Strings.SilenceSplit_Applying;
        try
        {
            if (_player != null)
                await _player.Pause();
            // The tab or scene can change while playback relinquishes its readers.
            if (!CanApply.Value || _stale || _disposed)
                return false;
            // Keep observing during preparation, including failures. Publication invalidates these
            // ranges too, but a failed preparation with no document edits can still be retried.
            var progress = new Progress<int>(value =>
            {
                // Progress callbacks are posted to the owning context and may arrive after the
                // operation or tab has ended. Never overwrite its final status with a late update.
                if (!_applying || _stale || _disposed)
                    return;
                Progress.Value = value;
                IsProgressIndeterminate.Value = value == 100;
                Status.Value =
                    value == 100 ? Strings.SilenceSplit_Applying : $"{Strings.SilenceSplit_Preparing} {value}%";
            });
            bool applied = await _service.ApplyAsync(
                _scene,
                _element,
                Ranges,
                (SilenceSplitMode)ModeIndex.Value,
                IncludeLinked.Value,
                _lifetime.Token,
                progress
            );
            if (_disposed)
                return false;
            _stale = true;
            CanApply.Value = false;
            if (applied)
                Progress.Value = 100;
            Status.Value = applied ? Strings.Completed : Strings.SilenceSplit_Stale;
            return applied;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _applying = false;
            if (!_disposed)
            {
                IsBusy.Value = false;
                IsProgressIndeterminate.Value = false;
            }
        }
    }

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        if (_stale)
            return;
        _stale = true;
        CanApply.Value = false;
        Status.Value = Strings.SilenceSplit_Stale;
        if (!_applying)
            _lifetime.Cancel();
    }

    private void ObserveScene(Scene scene)
    {
        if (_observedScenes.Add(scene))
            scene.Edited += OnSceneEdited;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (Scene scene in _observedScenes)
            scene.Edited -= OnSceneEdited;
        _observedScenes.Clear();
        _lifetime.Cancel();
        _subscriptions.Dispose();
        // AnalyzeAsync may still be unwinding; its captured token remains usable after disposal.
        _lifetime.Dispose();
    }
}
