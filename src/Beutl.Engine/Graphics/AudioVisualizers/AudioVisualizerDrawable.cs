using System.Collections.Immutable;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics.AudioVisualizers;

public abstract partial class AudioVisualizerDrawable : Drawable, IUncutEndInput
{
    public AudioVisualizerDrawable()
    {
        ScanProperties<AudioVisualizerDrawable>();
        HideProperty(ContinuedDuration);
        HideProperty(UncutDuration);
        Fill.Value = new SolidColorBrush(Colors.White);
    }

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<Sound?> Source { get; } = Property.CreateExpression<Sound?>();

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(1, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable(640f);

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(1, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(120f);

    [Display(Name = nameof(GraphicsStrings.Fill), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Brush?> Fill { get; } = Property.CreateExpression<Brush?>();

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_Gain), ResourceType = typeof(GraphicsStrings))]
    [Range(0.01f, 1000f)]
    public IExpressionProperty<float> Gain { get; } = Property.CreateAnimatable(1f);

    // How much of the sound was drawn before the start of this piece of a split element.
    [Browsable(false)]
    [SettingKind(SettingKind.Content)]
    public IProperty<MediaTime> ContinuedDuration { get; } = Property.CreateValue<MediaTime>();

    // Time from the start of this piece to the end of the element before it was split.
    [Browsable(false)]
    [SettingKind(SettingKind.Content)]
    public IProperty<MediaTime> UncutDuration { get; } = Property.CreateValue<MediaTime>();

    internal override bool SavesProperty(IProperty property)
        => (!ReferenceEquals(property, ContinuedDuration) || ContinuedDuration.Value != MediaTime.Zero)
            && (!ReferenceEquals(property, UncutDuration) || UncutDuration.Value != MediaTime.Zero)
            && base.SavesProperty(property);

    public abstract partial class Resource
    {
        private const int DefaultComposerSampleRate = 44100;

        private Composer? _composer;
        // Composes other ranges than the cached window. A composer keeps the state of effects such as a delay from one
        // range into the next when they follow on, so these ranges must not leave it to the cached window's.
        private Composer? _historyComposer;
        private Sound.Resource? _source;

        private float[] _cachedSamples = [];
        private int _cachedSampleLength;
        private int _cachedSampleRate;
        private MediaTime _cachedStart;
        private MediaTime _cachedDuration;
        private int _cachedSourceVersion = -1;

        // CompositionFrame の Objects 配列は _source が変わった時だけ作り直す。
        private ImmutableArray<EngineObject.Resource> _frameObjects;
        private Sound.Resource? _frameObjectsSource;

        public Sound.Resource? Source => _source;

        // The clock time the sound was read on, so the window and hold follow a source that came from a placement.
        internal MediaTime SampleClockTime { get; private set; }

        // What a piece of a split element draws of the sound around it, as the uncut element did.
        internal ClipMargins? Margins { get; private set; }

        /// <summary>
        /// Gets the number of valid samples in the cache. Zero means there is nothing to draw.
        /// </summary>
        protected internal int CachedSampleLength => _cachedSampleLength;

        /// <summary>
        /// Gets the sample rate the cached samples were composed at, or zero while the cache is empty.
        /// </summary>
        protected int CachedSampleRate => _cachedSampleRate;

        /// <summary>
        /// Gets the start of the time window the cached samples cover.
        /// </summary>
        protected MediaTime CachedStart => _cachedStart;

        /// <summary>
        /// Gets the length of the time window the cached samples cover.
        /// </summary>
        protected MediaTime CachedDuration => _cachedDuration;

        /// <summary>
        /// Gets the rate the visualizer's own composer runs at, which is available before any source has
        /// been composed and so can size the window <see cref="ComputeSampleWindow"/> asks for.
        /// </summary>
        protected int ComposerSampleRate => _composer?.SampleRate ?? DefaultComposerSampleRate;

        /// <summary>
        /// Gets the composed samples, mixed down to mono.
        /// </summary>
        /// <remarks>
        /// The span borrows the engine's pooled buffer, so it is valid only for the duration of the call
        /// that reads it; copy out whatever has to outlive that call.
        /// </remarks>
        protected ReadOnlySpan<float> CachedSampleSpan => _cachedSamples.AsSpan(0, _cachedSampleLength);

        protected override Size MeasureCore(Size availableSize)
        {
            return new Size(MathF.Max(1f, Width), MathF.Max(1f, Height));
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
            context.DrawNode(
                this,
                p => new AudioVisualizerRenderNode(p),
                (node, p) => node.Update(p));
        }

        partial void PostReconcile(AudioVisualizerDrawable obj, CompositionContext context)
        {
            // 音声処理は専用コンテキストで実行し、MediaReader 等のリソース共有を無効化する。
            // これにより、プレビュー/エンコード側が保持する共有カウンタを visualizer 側の読み出しで汚染しない。
            var audioContext = context.WithTime(context.Time);
            bool sourceVersionBumped = true;
            ResourceReconciler.ReconcileChildWithClock(this, audioContext, obj.Source, ref _source,
                ref sourceVersionBumped, out StandInClock? sourceClock);
            SampleClockTime = sourceClock?.Time ?? context.Time;

            if (_source == null || _source.IsDisposed)
            {
                if (_cachedSampleLength != 0)
                {
                    _cachedSampleLength = 0;
                    Version++;
                }
                _cachedSampleRate = 0;
                _cachedDuration = MediaTime.Zero;
                _cachedSourceVersion = -1;
                return;
            }

            _composer ??= new Composer { SampleRate = DefaultComposerSampleRate };
            ClipMargins? margins = ClipMargins.Create(obj.TimeRange.Value, ContinuedDuration, UncutDuration);
            // A sound with another range of its own was not cut with this element.
            if (margins is { } found && _source.RequireOriginal().TimeRange.Value != found.Clip) margins = null;
            if (Margins != margins)
            {
                Margins = margins;
                _cachedSourceVersion = -1;
            }
            (MediaTime start, MediaTime duration) = ComputeSampleWindow(SampleClockTime);
            EnsureSamplesComposed(start, duration);
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                _composer?.Dispose();
                _historyComposer?.Dispose();
                _source?.Dispose();
            }
            _composer = null;
            _historyComposer = null;
            _source = null;
            _cachedSamples = [];
        }

        /// <summary>
        /// Returns the time range of audio this visualizer draws at <paramref name="currentTime"/>.
        /// </summary>
        /// <remarks>
        /// The base resource calls this while it reconciles, before a derived resource has reconciled its own
        /// properties, so those still hold the previous reconcile's values, or <see langword="default"/> on a new
        /// resource. Evaluate the properties the window depends on in the derived resource's <c>PreReconcile</c>.
        /// </remarks>
        protected abstract (MediaTime Start, MediaTime Duration) ComputeSampleWindow(MediaTime currentTime);

        internal void RenderToCanvas(ImmediateCanvas canvas, Rect bounds)
        {
            if (Fill is null) return;
            RenderForeground(canvas, bounds);
        }

        protected abstract void RenderForeground(ImmediateCanvas canvas, Rect bounds);

        /// <summary>
        /// Composes the source over <paramref name="range"/>, mixed down to mono, into <paramref name="buffer"/>, without
        /// touching the cached window.
        /// </summary>
        /// <param name="range">The time range to compose.</param>
        /// <param name="buffer">The buffer to write to, replaced by a larger one when it is too small.</param>
        /// <returns>
        /// How many samples were written to the start of <paramref name="buffer"/>; 0 when there is no source or it gives
        /// none.
        /// </returns>
        protected int ComposeMono(TimeRange range, ref float[] buffer)
        {
            if (_composer == null || _source == null || _source.IsDisposed || range.Duration <= MediaTime.Zero)
                return 0;

            _historyComposer ??= new Composer { SampleRate = _composer.SampleRate };
            int sampleRate = ComposerSampleRate;
            return ComposeMonoInto(_historyComposer, range, ref buffer, ref sampleRate);
        }

        private int ComposeMonoInto(Composer composer, TimeRange range, ref float[] destination, ref int sampleRate)
        {
            Sound sound = _source!.RequireOriginal();
            composer.Margins = Margins;

            if (!ReferenceEquals(_frameObjectsSource, _source))
            {
                _frameObjects = ImmutableArray.Create<EngineObject.Resource>(_source);
                _frameObjectsSource = _source;
            }

            var frame = new CompositionFrame(
                _frameObjects,
                sound.TimeRange.Value,
                default,
                new CompositionEligibility([sound]));

            AudioBuffer? buffer = composer.Compose(range, frame);
            try
            {
                if (buffer == null || buffer.SampleCount == 0)
                    return 0;

                int n = buffer.SampleCount;
                if (destination.Length < n)
                {
                    destination = new float[n];
                }
                Span<float> dst = destination.AsSpan(0, n);
                Span<float> leftChannel = buffer.GetChannelData(0);
                if (buffer.ChannelCount >= 2)
                {
                    Span<float> rightChannel = buffer.GetChannelData(1);
                    for (int i = 0; i < n; i++)
                    {
                        dst[i] = (leftChannel[i] + rightChannel[i]) * 0.5f;
                    }
                }
                else
                {
                    leftChannel.CopyTo(dst);
                }
                sampleRate = buffer.SampleRate;
                return n;
            }
            finally
            {
                buffer?.Dispose();
            }
        }

        private void EnsureSamplesComposed(MediaTime targetStart, MediaTime targetDuration)
        {
            int rate = _composer!.SampleRate;

            if (targetDuration <= MediaTime.Zero)
            {
                if (_cachedSampleLength != 0)
                {
                    _cachedSampleLength = 0;
                    Version++;
                }
                _cachedSampleRate = rate;
                _cachedStart = targetStart;
                _cachedDuration = MediaTime.Zero;
                _cachedSourceVersion = _source!.Version;
                return;
            }

            bool needsRecompose = _cachedSourceVersion != _source!.Version
                || _cachedStart != targetStart
                || _cachedDuration != targetDuration
                || _cachedSampleRate != rate;

            if (!needsRecompose) return;

            int length = ComposeMonoInto(_composer!, new TimeRange(targetStart, targetDuration), ref _cachedSamples, ref rate);
            _cachedSampleLength = length;
            _cachedSampleRate = rate;
            _cachedStart = targetStart;
            _cachedDuration = targetDuration;
            _cachedSourceVersion = _source.Version;
            Version++;
        }
    }
}
