using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

[Display(Name = nameof(AudioStrings.SceneSound), ResourceType = typeof(AudioStrings))]
public sealed partial class SceneSound : Sound, ITimeMappedSource, IScenePlacement
{
    // Moves with every edit of InputValues, which changes the sound of the scene as an edit of the scene does.
    private int _inputValuesVersion;

    public SceneSound()
    {
        ScanProperties<SceneSound>();
        // They belong in the fields of the scene's inputs, not in a list of their own.
        HideProperty(InputValues);
        InputValues.Edited += (_, _) => Interlocked.Increment(ref _inputValuesVersion);
    }

    [Display(Name = nameof(AudioStrings.SceneSound_ReferencedScene), ResourceType = typeof(AudioStrings))]
    public IExpressionProperty<Scene?> ReferencedScene { get; } = Property.CreateReference<Scene?>();

    // The values this placement gives to the inputs of the scene it plays. Saved only when there are any.
    [NotAutoSerialized]
    public IListProperty<SceneInputValue> InputValues { get; } = new ListProperty<SceneInputValue>();

    IReadOnlyList<IProperty> IScenePlacement.TimeMapping => [OffsetPosition, Speed];

    SceneClock IScenePlacement.CreateClock(Scene scene, MediaTime time)
    {
        var clock = new SceneSoundClock();
        clock.BeginWindow(this, scene, time, new AnimationSampler(), sampleRate: 44100);
        return clock;
    }

    bool ITimeMappedSource.HasDynamicTimeline => SceneReference.IsDynamic(ReferencedScene);

    MediaTime? ITimeMappedSource.GetSourceDuration(DecoderRegistry decoders) => SceneReference.GetDuration(this, ReferencedScene);

    // Hidden, but a list like any other for what edits the sound.
    internal override bool IsBaseField(IProperty property)
        => !ReferenceEquals(property, InputValues) && base.IsBaseField(property);

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        this.SerializeInputValues(context);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        this.DeserializeInputValues(context);
    }

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        if (!IsEnabled.Value)
        {
            context.Clear();
            return;
        }

        var r = (Resource)resource;
        if (r.ReferencedScene == null)
        {
            context.Clear();
            AudioReadScope.AddUnavailableSource(context, TimeRange.Value);
            return;
        }

        var sourceNode = context.CreateNode(
            parameters: r,
            factory: r => new SceneNode(r) { Layout = context.ChannelLayout },
            updater: (r, node) =>
            {
                node._resource = r;
                node.Layout = context.ChannelLayout;
            },
            comparer: static (r, node) => node._resource == r
        );

        var shiftNode = context.CreateShiftNode(OffsetPosition);
        context.Connect(sourceNode, shiftNode);

        var speedNode = context.CreateSpeedNode(Speed);
        context.Connect(shiftNode, speedNode);

        ComposeOutputStages(context, speedNode, context.ChannelLayout);
    }

    public partial class Resource
    {
        internal static readonly SceneEvaluationGuard s_evaluatingScenes = new();
        internal SceneCompositor? _compositor;
        // The scene whose mix plays this sound, or null when it plays in none, as an audio visualizer's source does.
        internal Scene? _holder;
        // The compositor and its playback version that Version last moved for.
        private SceneCompositor? _versionedCompositor;
        private int _playbackVersion;
        private int _inputValuesVersion;

        public override SoundSource.Resource? GetSoundSource() => null;

        partial void PostReconcile(SceneSound obj, CompositionContext context)
        {
            _holder = SceneCompositor.FindHolder(context, CompositionTarget.Audio);
            // A mix evaluates its sounds on the path it then plays them on, so a reference that will stay silent there
            // needs no compositor.
            Scene? scene = ReferencedScene;
            SceneCompositor.Refresh(ref _compositor, scene != null && s_evaluatingScenes.CanEnter(scene, _holder) ? scene : null, obj, context);

            int inputValuesVersion = Volatile.Read(ref obj._inputValuesVersion);
            if (_inputValuesVersion != inputValuesVersion)
            {
                _inputValuesVersion = inputValuesVersion;
                _compositor?.InvalidatePlayback();
            }

            // An edit of the referenced scene, or of a scene nested in it, changes no property of this sound. A cache keyed on
            // this resource, such as an audio visualizer's samples, still has to read the sound again.
            int playbackVersion = _compositor?.PlaybackVersion ?? 0;
            if (!ReferenceEquals(_versionedCompositor, _compositor) || _playbackVersion != playbackVersion)
            {
                _versionedCompositor = _compositor;
                _playbackVersion = playbackVersion;
                Version++;
            }
        }

        partial void PostDispose(bool disposing)
        {
            _compositor?.Dispose();
            _compositor = null;
            _versionedCompositor = null;
        }
    }

    private sealed class SceneNode(Resource? resource) : AudioNode
    {
        internal Resource? _resource = resource;
        private readonly SceneSoundClock _clock = new();
        private SceneComposer? _composer;
        internal AudioChannelLayout Layout { get; set; }

        protected override AudioBuffer CreateSilentFlush(AudioProcessContext context)
            => new(context.SampleRate, Layout.ChannelCount, context.GetSampleCount());

        public override AudioBuffer Process(AudioProcessContext context)
        {
            var scene = _resource?.ReferencedScene;
            var compositor = _resource?._compositor;
            // A scene that plays itself, directly or through other scenes, plays one copy of itself: the reference that
            // would play a scene a third time on this path, inside that copy, is silent.
            SceneEvaluationGuard.Scope scope = default;
            if (scene != null && !Resource.s_evaluatingScenes.TryEnter(scene, _resource!._holder, out scope))
                return CreateSilentFlush(context);

            using (scope)
            {
                if (scene == null || compositor == null)
                {
                    AudioReadScope.ReportFailure();
                    return CreateSilentFlush(context);
                }

                if (_composer is not { } composer || composer.Compositor != compositor
                    || composer.SampleRate != context.SampleRate || composer.ChannelLayout != Layout)
                {
                    _composer?.Dispose();
                    _composer = composer = new SceneComposer(compositor)
                    {
                        SampleRate = context.SampleRate,
                        ChannelLayout = Layout,
                    };
                }

                // Keep the compensated mix on the referenced-scene timeline. At a trim, read
                // enough held samples to finish that mix without taking live input past the cut.
                MediaTime start = scene.Start.Value;
                MediaTime duration = scene.Duration.Value;
                if (context.ProcessEndTime is { } terminal && terminal < duration)
                    duration = terminal;
                TimeRange window = context.TimeRange.AddStart(start);
                composer.Substitute = CreateSubstitute(context, scene);
                return composer.ComposePlayback(window, start + duration) ?? CreateSilentFlush(context);
            }
        }

        public override AudioBuffer Flush(AudioProcessContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var scene = _resource?.ReferencedScene;
            var compositor = _resource?._compositor;
            if (_composer is not { HasCompensatedPlayback: false } composer || composer.Compositor != compositor
                || composer.ChannelLayout != Layout || composer.SampleRate != context.SampleRate
                || scene is null || compositor is null
                || !Resource.s_evaluatingScenes.TryEnter(scene, _resource!._holder, out SceneEvaluationGuard.Scope scope))
                return CreateSilentFlush(context);

            using (scope)
            {
                TimeRange window = context.TimeRange.AddStart(scene.Start.Value);
                CompositionFrame frame = composer.EvaluateFrame(window);
                composer.MasterGain = scene.MasterGain;
                return composer.Flush(window, frame.Eligibility)
                    ?? CreateSilentFlush(context);
            }
        }

        // What stands in for the inputs of scene at a moment of it while this window is played, or null when the placement gives
        // them no values.
        private Func<MediaTime, ObjectSubstitution?>? CreateSubstitute(AudioProcessContext context, Scene scene)
        {
            if (_resource?.GetOriginal() is not { } sound || sound.CreateStandIns(scene) is not { } standIns) return null;

            _clock.BeginWindow(sound, scene, context.OriginalTimeRange.Start, context.AnimationSampler, context.SampleRate);
            Func<MediaTime, ObjectSubstitution?>? outer = context.AnimationSampler.Substitute;
            return time =>
            {
                MediaTime placed = _clock.FromScene(time);
                return new ObjectSubstitution(standIns, placed - time, outer?.Invoke(placed));
            };
        }

        // An embed can still contain outputs with independent, varying latencies.
        internal override bool HasFixedLatency(int sampleRate) => false;

        public override int GetTotalLatencySamples(int sampleRate)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
            return _composer is { HasCompensatedPlayback: false } composer ? composer.GetTotalLatencySamples(sampleRate) : 0;
        }

        public override int GetDrainLatencySamples(int sampleRate)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
            return _composer is { HasCompensatedPlayback: false } composer ? composer.GetDrainLatencySamples(sampleRate) : 0;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            _composer?.Dispose();
            _composer = null;
            _clock.Dispose();
        }
    }
}
