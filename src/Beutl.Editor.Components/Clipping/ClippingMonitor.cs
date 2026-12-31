using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Threading;
using Microsoft.Extensions.Logging;
using UiThread = Avalonia.Threading.Dispatcher;

namespace Beutl.Editor.Components.Clipping;

// Knows where the sound of an open scene is over 0 dB by more than the threshold of the settings, in the mix and in each sound alone.
// After an edit it measures the seconds that the edit can have changed, on the compose thread behind everything else that is composed
// there. What was found stays until it is measured again. It belongs to the UI thread.
internal sealed class ClippingMonitor : IDisposable
{
    // An effect that remembers what it heard, such as a compressor, is given this much before the first second that is measured.
    private const int LeadIn = 2;
    // Of a scene without a sensible end, only this much is measured.
    private const int MaxSeconds = 100 * 60 * 60;
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan s_showInterval = TimeSpan.FromMilliseconds(500);
    private static readonly MediaTime s_tail = MediaTime.FromSeconds(1);
    // Ducking still changes a sound for a while after the one that it makes room for.
    private static readonly MediaTime s_duckingTail = MediaTime.FromSeconds(DuckingNode.MaxReleaseMs / 1000);
    private static readonly ILogger s_logger = Log.CreateLogger<ClippingMonitor>();

    private readonly Scene _scene;
    private readonly FontManager _fonts;
    private readonly DecoderRegistry _decoders;
    private readonly IProperty<float> _thresholdDb;
    private readonly Func<bool> _isPlaying;
    private readonly CompositeDisposable _disposables = [];
    private readonly DispatcherTimer _timer;
    private readonly List<TimeRange> _editedRanges = [];
    private bool _isAllEdited = true;
    private bool _isForced = true;
    private ClippingScanner _scanner;
    private int _version;
    private MediaTime _origin;
    private MediaTime _end;
    private ClippingBlock?[] _blocks = [];
    private bool[] _isMeasured = [];
    // Moves when blocks become out of date, so that one that is being measured then is not taken.
    private int _generation;
    private bool _isScanning;
    private bool _isDisposed;
    private bool _hasFailed;
    private Dictionary<Sound, IReadOnlyList<ClippingRange>> _sounds = new(ReferenceEqualityComparer.Instance);

    public ClippingMonitor(Scene scene, FontManager fonts, DecoderRegistry decoders, IProperty<float> thresholdDb, Func<bool> isPlaying)
    {
        _scene = scene;
        _fonts = fonts;
        _decoders = decoders;
        _thresholdDb = thresholdDb;
        _isPlaying = isPlaying;
        _scanner = new ClippingScanner(scene, fonts, decoders);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_debounce };
        _timer.Tick += (_, _) => Refresh();

        scene.Edited += OnSceneEdited;
        Disposable.Create(() => scene.Edited -= OnSceneEdited).DisposeWith(_disposables);
        // None of these raises Edited of the scene.
        scene.Start.GetObservable().Skip(1).Select(_ => 0)
            .Merge(scene.Duration.GetObservable().Skip(1).Select(_ => 0))
            .Merge(scene.SampleRate.GetObservable().Skip(1).Select(_ => 0))
            .Merge(scene.ChannelLayout.GetObservable().Skip(1).Select(_ => 0))
            .Subscribe(_ => Schedule())
            .DisposeWith(_disposables);
        scene.MasterVolume.GetObservable().Skip(1).Merge(thresholdDb.GetObservable().Skip(1))
            .Subscribe(_ => InvalidateAll())
            .DisposeWith(_disposables);
        // A sound that nothing could read before can be read now.
        EventHandler decodersChanged = (_, _) => UiThread.UIThread.Post(InvalidateAll);
        decoders.DecodersChanged += decodersChanged;
        Disposable.Create(() => decoders.DecodersChanged -= decodersChanged).DisposeWith(_disposables);
        Schedule();
    }

    // Raised on the UI thread when something else is known than before.
    public event EventHandler? Changed;

    // Of the mix, in times of the scene.
    public IReadOnlyList<ClippingRange> Mix { get; private set; } = [];

    // Of one sound alone, in times from its start.
    public IReadOnlyList<ClippingRange> GetRanges(Sound sound) => _sounds.GetValueOrDefault(sound, []);

    internal bool IsSettled => !_timer.IsEnabled && !_isScanning;

    // For tests, with those of the lead-ins.
    internal int MeasuredSeconds { get; private set; }

    // For an edit that the scene does not raise, such as one in a scene that it plays.
    public void Invalidate(IEnumerable<TimeRange> ranges)
    {
        _editedRanges.AddRange(ranges);
        _isForced = true;
        Schedule();
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _timer.Stop();
        _disposables.Dispose();
        // The second that is being measured ends first.
        if (!_isScanning) DisposeScanner(_scanner);
    }

    private static void DisposeScanner(ClippingScanner scanner)
        => ComposeThread.Dispatcher.Dispatch(scanner.Dispose, DispatchPriority.Low);

    private void InvalidateAll()
    {
        _isAllEdited = true;
        _isForced = true;
        Schedule();
    }

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        if (e is ElementEditedEventArgs { AffectedRange.IsDefaultOrEmpty: false } edited)
            _editedRanges.AddRange(edited.AffectedRange);
        else if ((sender is IProperty property ? property.GetOwnerObject() : sender) is IHierarchical part
                 && part.FindHierarchicalParent<Element>(includeSelf: true) is { } element)
            _editedRanges.Add(element.Range);
        else
            _isAllEdited = true;
        Schedule();
    }

    private void Schedule()
    {
        if (_isDisposed) return;

        _timer.Stop();
        _timer.Start();
    }

    private void Refresh()
    {
        _timer.Stop();
        if (_isDisposed) return;

        FindEdited();
        if (!_isScanning) _ = ScanAsync();
    }

    private void FindEdited()
    {
        if (_scanner.SampleRate != _scene.GetSampleRate() || _scanner.ChannelLayout != _scene.GetChannelLayout())
        {
            DisposeScanner(_scanner);
            _scanner = new ClippingScanner(_scene, _fonts, _decoders);
            _isForced = _isAllEdited = true;
        }

        MediaTime origin = _scene.Start.Value;
        MediaTime end = origin + _scene.Duration.Value;
        if (origin != _origin)
        {
            _blocks = [];
            _isMeasured = [];
        }

        long blockLength = ClippingScanner.BlockLength.Flicks;
        int count = (int)Math.Min(MaxSeconds, ((end - origin).Flicks + blockLength - 1) / blockLength);
        if (origin != _origin || end != _end)
        {
            // The last second can be a part of one, which another end makes longer or shorter.
            if (_isMeasured.Length > 0) _isMeasured[^1] = false;
            Array.Resize(ref _blocks, Math.Max(0, count));
            Array.Resize(ref _isMeasured, Math.Max(0, count));
            if (_isMeasured.Length > 0) _isMeasured[^1] = false;
            _origin = origin;
            _end = end;
            _generation++;
        }

        int version = _scanner.Version;
        if (_isForced || version != _version)
        {
            // An expression can take a value from anywhere in the scene.
            if (_isAllEdited || _scanner.HasExpressions)
            {
                Array.Clear(_isMeasured);
            }
            else
            {
                MediaTime tail = HasDucking() ? s_duckingTail : s_tail;
                foreach (TimeRange range in _editedRanges)
                {
                    long first = Math.Max(0, (range.Start - _origin).Flicks / blockLength);
                    long last = Math.Min(_isMeasured.Length - 1, (range.End + tail - _origin).Flicks / blockLength);
                    for (long i = first; i <= last; i++)
                        _isMeasured[i] = false;
                }
            }

            _generation++;
        }

        SkipSilence();
        _version = version;
        _editedRanges.Clear();
        _isAllEdited = false;
        _isForced = false;
    }

    private bool HasDucking()
    {
        return _scene.Children.SelectMany(element => element.Objects).OfType<Sound>().Any(sound => Ducks(sound.Effect.Value));

        static bool Ducks(AudioEffect? effect)
            => effect is DuckingEffect || (effect is AudioEffectGroup group && group.Children.Any(Ducks));
    }

    // A second without an element that can be heard needs no composer to say so.
    private void SkipSilence()
    {
        if (!_isMeasured.Contains(false)) return;

        var isHeard = new bool[_isMeasured.Length];
        long blockLength = ClippingScanner.BlockLength.Flicks;
        foreach (Element element in _scene.Children)
        {
            if (!element.Objects.Any(item => item.GetCompositionTarget() != CompositionTarget.Graphics)) continue;

            TimeRange range = element.Range;
            long first = Math.Max(0, (range.Start - _origin).Flicks / blockLength);
            long last = Math.Min(isHeard.Length - 1, (range.End - _origin).Flicks / blockLength);
            for (long i = first; i <= last; i++)
                isHeard[i] = true;
        }

        for (int i = 0; i < isHeard.Length; i++)
        {
            if (isHeard[i] || _isMeasured[i]) continue;

            _blocks[i] = null;
            _isMeasured[i] = true;
        }
    }

    private async Task ScanAsync()
    {
        _isScanning = true;
        try
        {
            // The composer goes on without a lead-in with the second after the last one.
            int next = 0;
            bool isContinued = false;
            DateTime shownAt = DateTime.UtcNow;
            while (!_isDisposed && !_timer.IsEnabled && FindNext(next) is { } index)
            {
                if (_isPlaying())
                {
                    isContinued = false;
                    await Task.Delay(s_showInterval);
                    continue;
                }

                int generation = _generation;
                bool isCurrent = true;
                for (int i = isContinued && index == next ? index : Math.Max(0, index - LeadIn); i <= index && isCurrent; i++)
                {
                    ClippingBlock block = await MeasureAsync(i);
                    isCurrent = !_isDisposed && generation == _generation;
                    if (isCurrent && i == index)
                    {
                        _blocks[index] = block;
                        _isMeasured[index] = true;
                    }
                }

                isContinued = isCurrent;
                next = index + 1;
                if (isCurrent && DateTime.UtcNow - shownAt > s_showInterval)
                {
                    Show();
                    shownAt = DateTime.UtcNow;
                }
            }

            if (!_isDisposed) Show();
        }
        finally
        {
            _isScanning = false;
            ClippingScanner scanner = _scanner;
            if (_isDisposed)
                DisposeScanner(scanner);
            else
                ComposeThread.Dispatcher.Dispatch(scanner.ReleaseSources, DispatchPriority.Low);
        }
    }

    // The first second from next on that is out of date, and after the last one those before.
    private int? FindNext(int next)
    {
        for (int i = 0; i < _isMeasured.Length; i++)
        {
            int index = (next + i) % _isMeasured.Length;
            if (!_isMeasured[index]) return index;
        }

        return null;
    }

    private async Task<ClippingBlock> MeasureAsync(int index)
    {
        MeasuredSeconds++;
        ClippingScanner scanner = _scanner;
        MediaTime origin = _origin;
        MediaTime end = _end;
        float thresholdDb = _thresholdDb.Value;
        try
        {
            return await ComposeThread.Dispatcher.InvokeAsync(() => scanner.Measure(origin, index, end, thresholdDb), DispatchPriority.Low);
        }
        catch (Exception ex)
        {
            // As on the timeline: a sound that cannot be played has no marks. One line is enough for all of its seconds.
            if (!_hasFailed) s_logger.LogWarning(ex, "Failed to look for clipping in the sound of a scene.");
            _hasFailed = true;
            return ClippingBlock.Empty;
        }
    }

    private void Show()
    {
        var mix = new List<ClippingRange>();
        var sounds = new Dictionary<Sound, List<ClippingRange>>(ReferenceEqualityComparer.Instance);
        foreach (ClippingBlock? block in _blocks)
        {
            if (block is null) continue;

            foreach (ClippingRange range in block.Mix)
                ClippingRange.Append(mix, range);
            foreach ((Sound sound, List<ClippingRange> ranges) in block.Sounds)
            {
                if (!sounds.TryGetValue(sound, out List<ClippingRange>? all))
                    sounds.Add(sound, all = []);
                all.AddRange(ranges);
            }
        }

        var shown = new Dictionary<Sound, IReadOnlyList<ClippingRange>>(ReferenceEqualityComparer.Instance);
        foreach ((Sound sound, List<ClippingRange> ranges) in sounds)
        {
            var merged = new List<ClippingRange>(ranges.Count);
            foreach (ClippingRange range in ranges.OrderBy(range => range.Start))
                ClippingRange.Append(merged, range);
            shown.Add(sound, merged);
        }

        if (Mix.SequenceEqual(mix) && _sounds.Count == shown.Count
            && shown.All(pair => _sounds.TryGetValue(pair.Key, out IReadOnlyList<ClippingRange>? known) && known.SequenceEqual(pair.Value)))
        {
            return;
        }

        Mix = mix;
        _sounds = shown;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
