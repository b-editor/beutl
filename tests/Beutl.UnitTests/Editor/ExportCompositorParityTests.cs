using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

// Draws each scene frame by frame and holds the export check and the input warnings to what the compositor did.
[TestFixture]
public sealed class ExportCompositorParityTests
{
    private const int FrameCount = 120;

    // Ranges start and end on every third frame, a tenth of a second.
    private const int RangeStep = 3;

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    public enum Placement
    {
        BeforeTheCut,
        AfterTheCut,
        AcrossTheCut,
    }

    [Test]
    public void ALoneClipWithATransitionAtEachEnd() => AssertAgrees(LoneClip());

    [Test]
    public void TwoClips([Values] Placement placement) => AssertAgrees(TwoClipsWithSound(placement));

    [Test]
    public void PortalGroups([Values] Placement placement)
    {
        Scene scene = GroupsOverTheirShots(placement);
        Element nothingBeneath = Add(scene, Group(), layer: 2, start: 0, end: 4);

        Assert.That(FlowInputDiagnostics.FindMissingInputs(scene, nothingBeneath), Is.Not.Empty);
        AssertAgrees(scene);
    }

    [Test]
    public void ASceneChangeBetweenTwoBackdrops([Values] Placement placement) =>
        AssertAgrees(BackdropSceneChange(placement));

    [Test]
    public void SceneReferences([Values] Placement placement) => AssertAgrees(ReferencedTwoClips(placement));

    [Test]
    public void SoloAndMutedLayers()
    {
        (Scene scene, Element mutedInput) = SoloAndMute();
        Drawn[] frames = DrawFrames(scene);

        Assert.That(
            frames.SelectMany(f => f.Picture.Concat(f.Sound)).Distinct(),
            Is.EquivalentTo(new[] { "solo", "soloSound" })
        );
        Assert.That(Differences(scene, frames), Is.Empty);
        Assert.That(RangeDifferences(scene, [.. frames.Select(f => f.Picture.Concat(f.Sound))]), Is.Empty);
        // The warnings leave solo and mute out on purpose, so a group whose only input is muted is not warned.
        Assert.That(WarningDisagreements(scene, frames), Is.EqualTo(new[] { mutedInput }));
    }

    // Known: https://github.com/b-editor/beutl/issues/4419, item 4.
    [Test]
    public void Issue4419_ABackdropPairOverASpanningGroup_RequiresTheShotTheGroupHolds([Values] Placement placement) =>
        AssertDiffers(
            BackdropsOverASpanningGroup(placement),
            HeldFrames(placement, "requires b, not drawn", "requires a, not drawn")
        );

    // Known: https://github.com/b-editor/beutl/issues/4412, item 3, the frame's inputs kept by a held side.
    [Test]
    public void Issue4412_AHeldSideReachingASpanningGroup_RequiresAShotNothingDraws([Values] Placement placement) =>
        AssertDiffers(
            GroupsReachingASpanningGroup(placement),
            HeldFrames(placement, "requires b, not drawn", "requires a, not drawn")
        );

    // Known: https://github.com/b-editor/beutl/issues/4412, item 3, a spanning portal's own portal.
    [Test]
    public void Issue4412_AHeldSideReachingASpanningPortal_MissesAShotItDraws([Values] Placement placement) =>
        AssertDiffers(
            GroupsReachingASpanningPortal(placement),
            HeldFrames(placement, "draws b, not required", "draws a, not required")
        );

    // Known: https://github.com/b-editor/beutl/issues/4412, item 3, an inner participant behind a hidden matte.
    [Test]
    public void Issue4412_AHiddenMatteBehindAnInnerTransition_MissesAShotItDraws() =>
        AssertDiffers(HiddenMatteBehindAnInnerTransition(), ("draws b, not required", 60, 89));

    // The frames a transition side is held on, and the difference each shows.
    private static (string What, int First, int Last)[] HeldFrames(Placement placement, string before, string after) =>
        placement switch
        {
            Placement.BeforeTheCut => [(before, 30, 59)],
            Placement.AfterTheCut => [(after, 60, 89)],
            _ => [(before, 30, 59), (after, 60, 89)],
        };

    private static void AssertAgrees(Scene scene)
    {
        Drawn[] frames = DrawFrames(scene);

        Assert.Multiple(() =>
        {
            Assert.That(frames.SelectMany(f => f.Picture), Is.Not.Empty);
            Assert.That(Differences(scene, frames), Is.Empty);
            Assert.That(RangeDifferences(scene, [.. frames.Select(f => f.Picture.Concat(f.Sound))]), Is.Empty);
            Assert.That(WarningDisagreements(scene, frames), Is.Empty);
        });
    }

    // The export check differs from the drawing on exactly these frames. A range asks for what its frames ask for together,
    // so the frames also say how each range differs.
    private static void AssertDiffers(Scene scene, params (string What, int First, int Last)[] known)
    {
        Drawn[] frames = DrawFrames(scene);

        Assert.Multiple(() =>
        {
            Assert.That(
                Differences(scene, frames),
                Is.EquivalentTo(
                    known.SelectMany(k =>
                        Enumerable.Range(k.First, k.Last - k.First + 1).Select(i => new Difference(k.What, i, i))
                    )
                )
            );
            Assert.That(
                RangeDifferences(scene, [.. frames.Select((f, i) => RequiredOn(scene, i).Concat(f.Sound))]),
                Is.Empty
            );
            Assert.That(WarningDisagreements(scene, frames), Is.Empty);
        });
    }

    private Scene LoneClip()
    {
        Scene scene = NewScene();
        Element clip = Add(scene, Video("a"), layer: 0, start: 1, end: 3);
        clip.EnterTransition.Value = Transition();
        clip.ExitTransition.Value = Transition();
        return scene;
    }

    private Scene TwoClipsWithSound(Placement placement)
    {
        Scene scene = NewScene();
        Dissolve(
            Add(scene, Video("a"), layer: 0, start: 0, end: 2),
            Add(scene, Video("b"), layer: 0, start: 2, end: 4),
            placement
        );
        Add(scene, Sound("sa"), layer: 1, start: 0, end: 2);
        Add(scene, Sound("sb"), layer: 1, start: 2, end: 4);
        return scene;
    }

    // A group on each side of a dissolve, each drawing the shot of the layer beneath.
    private Scene GroupsOverTheirShots(Placement placement)
    {
        Scene scene = NewScene();
        Dissolve(
            Add(scene, Group(), layer: 0, start: 0, end: 2),
            Add(scene, Group(), layer: 0, start: 2, end: 4),
            placement
        );
        Add(scene, Video("a"), layer: 1, start: 0, end: 2);
        Add(scene, Video("b"), layer: 1, start: 2, end: 4);
        return scene;
    }

    private Scene BackdropSceneChange(Placement placement)
    {
        Scene scene = NewScene();
        Add(scene, Video("a"), layer: 0, start: 0, end: 2);
        Add(scene, Video("b"), layer: 0, start: 2, end: 4);
        Dissolve(
            Add(scene, new SourceBackdrop(), layer: 1, start: 0, end: 2),
            Add(scene, new SourceBackdrop(), layer: 1, start: 2, end: 4),
            placement
        );
        return scene;
    }

    private (Scene Scene, Element MutedInput) SoloAndMute()
    {
        Scene scene = NewScene();
        Add(scene, Video("solo"), layer: 0, start: 0, end: 4);
        Add(scene, Video("other"), layer: 1, start: 0, end: 4);
        Add(scene, Video("mutedPicture"), layer: 2, start: 0, end: 4);
        Add(scene, Sound("soloSound"), layer: 3, start: 0, end: 4);
        Add(scene, Sound("mutedSound"), layer: 4, start: 0, end: 4);
        // A group whose only input is on a muted layer.
        Element mutedInput = Add(scene, Group(), layer: 5, start: 0, end: 2);
        Add(scene, Video("mutedInput"), layer: 6, start: 0, end: 4);
        foreach (int layer in new[] { 0, 3, 4, 5, 6 })
            scene.Layers.Add(new TimelineLayer { ZIndex = { Value = layer }, IsSolo = { Value = true } });
        scene.Layers.Single(l => l.ZIndex.Value == 4).IsAudioMuted.Value = true;
        scene.Layers.Single(l => l.ZIndex.Value == 6).IsVideoMuted.Value = true;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } });
        return (scene, mutedInput);
    }

    private Scene ReferencedTwoClips(Placement placement)
    {
        Scene child = TwoClipsWithSound(placement);
        Scene root = NewScene();
        var drawable = new SceneDrawable();
        drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, child);
        var sound = new SceneSound();
        sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, child);
        Add(root, drawable, layer: 0, start: 0.5, end: 3.5);
        Add(root, sound, layer: 1, start: 0.5, end: 3.5);
        return root;
    }

    private Scene BackdropsOverASpanningGroup(Placement placement)
    {
        Scene scene = NewScene();
        Add(scene, Group(), layer: 0, start: 0, end: 4);
        Add(scene, Video("a"), layer: 1, start: 0, end: 2);
        Add(scene, Video("b"), layer: 1, start: 2, end: 4);
        Dissolve(
            Add(scene, new SourceBackdrop(), layer: 2, start: 0, end: 2),
            Add(scene, new SourceBackdrop(), layer: 2, start: 2, end: 4),
            placement
        );
        return scene;
    }

    private Scene GroupsReachingASpanningGroup(Placement placement)
    {
        Scene scene = NewScene();
        Dissolve(
            Add(scene, Group(), layer: 0, start: 0, end: 2, imports: 2),
            Add(scene, Group(), layer: 0, start: 2, end: 4, imports: 2),
            placement
        );
        Add(scene, Group(), layer: 1, start: 0, end: 4);
        Add(scene, Video("a"), layer: 2, start: 0, end: 2);
        Add(scene, Video("b"), layer: 2, start: 2, end: 4);
        return scene;
    }

    private Scene GroupsReachingASpanningPortal(Placement placement)
    {
        Scene scene = NewScene();
        Dissolve(
            Add(scene, Group(), layer: 0, start: 0, end: 2),
            Add(scene, Group(), layer: 0, start: 2, end: 4),
            placement
        );
        Add(scene, new PortalObject { Count = { Value = 1 } }, layer: 1, start: 0, end: 4);
        Add(scene, Video("a"), layer: 2, start: 0, end: 2);
        Add(scene, Video("b"), layer: 2, start: 2, end: 4);
        return scene;
    }

    private Scene HiddenMatteBehindAnInnerTransition()
    {
        Scene scene = NewScene();
        Element consumer = Add(scene, new RectShape(), layer: 0, start: 0, end: 4);
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        Element group = Add(scene, Group(), layer: 1, start: 0, end: 2);
        Element shape = Add(scene, new RectShape(), layer: 1, start: 2, end: 4);
        Dissolve(group, shape, Placement.AcrossTheCut);
        Element a = Add(scene, Video("a"), layer: 2, start: 0, end: 2.1);
        Element b = Add(scene, Video("b"), layer: 2, start: 2.1, end: 4);
        Dissolve(a, b, Placement.AcrossTheCut);
        foreach (Element hidden in new[] { group, shape, a, b })
            hidden.IsVisibleInOutput.Value = false;
        return scene;
    }

    private static Drawn[] DrawFrames(Scene scene)
    {
        Rational rate = scene.GetFrameRate();
        return [.. Enumerable.Range(0, FrameCount).Select(i => Draw(scene, MediaTime.FromFrames(i, rate)))];
    }

    // Where the export check asks for other pictures than were drawn, on each frame alone as Save Frame asks.
    private static List<Difference> Differences(Scene scene, Drawn[] frames) =>
        [.. frames.SelectMany((frame, i) => Compare(RequiredOn(scene, i), frame.Picture, i, i))];

    // The ranges on which the export check asks for other files than perFrame has for their frames together.
    private static List<Difference> RangeDifferences(Scene scene, IEnumerable<string>[] perFrame)
    {
        Rational rate = scene.GetFrameRate();
        var differences = new List<Difference>();
        for (int from = 0; from < FrameCount; from += RangeStep)
        {
            var expected = new HashSet<string>();
            for (int to = from + 1; to <= FrameCount; to++)
            {
                expected.UnionWith(perFrame[to - 1]);
                if (to % RangeStep != 0)
                    continue;

                var range = TimeRange.FromRange(MediaTime.FromFrames(from, rate), MediaTime.FromFrames(to, rate));
                differences.AddRange(
                    Compare(
                        ExportSourceValidator.CollectRenderableSources(scene, range).Select(Name),
                        expected,
                        from,
                        to
                    )
                );
            }
        }

        return differences;
    }

    private static string[] RequiredOn(Scene scene, int frame) =>
        [
            .. ExportSourceValidator
                .CollectRenderableSources(scene, MediaTime.FromFrames(frame, scene.GetFrameRate()))
                .Select(Name),
        ];

    private static IEnumerable<Difference> Compare(
        IEnumerable<string> required,
        IReadOnlySet<string> drawn,
        int from,
        int to
    ) =>
        required
            .Except(drawn)
            .Select(extra => new Difference($"requires {extra}, not drawn", from, to))
            .Concat(
                drawn.Except(required).Select(missing => new Difference($"draws {missing}, not required", from, to))
            );

    // The clips whose group the warnings call unfed while a frame of the clip fed it, or the other way round.
    private static List<Element> WarningDisagreements(Scene scene, Drawn[] frames)
    {
        Rational rate = scene.GetFrameRate();
        var disagreements = new List<Element>();
        foreach (Element element in scene.Children)
        {
            foreach (DrawableGroup group in element.Objects.OfType<DrawableGroup>())
            {
                bool fed = frames
                    .Where((_, i) => element.Range.Contains(MediaTime.FromFrames(i, rate)))
                    .Any(frame => frame.Fed.Contains(group));
                if (FlowInputDiagnostics.FindMissingInputs(scene, element).Contains(group) == fed)
                    disagreements.Add(element);
            }
        }

        return disagreements;
    }

    // What one frame of the scene drew and fed, and what its sound read, from a compositor that has drawn nothing else.
    // Pictures count when they are opened, because the compositor reads no frames; sounds only when samples are read,
    // because a scene reference opens every sound up to its scene's end to measure latency.
    private static Drawn Draw(Scene scene, MediaTime time)
    {
        var opened = new HashSet<string>();
        var read = new HashSet<string>();
        var fed = new HashSet<EngineObject>();
        var decoders = new DecoderRegistry(new());
        decoders.Register(new RecordingDecoderInfo(opened, read));
        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty with { Decoders = decoders })
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
            ElementEvaluated = (_, resources) =>
            {
                foreach (DrawableGroup.Resource group in resources.OfType<DrawableGroup.Resource>())
                {
                    if (group.Children.Count > 0)
                        fed.Add(group.GetOriginal());
                }
            },
        };
        compositor.EvaluateGraphics(time);
        HashSet<string> picture = [.. opened.Select(Name)];
        read.Clear();
        // The sound is composed, not only evaluated: a scene reference opens its scene's files as it plays.
        using var composer = new SceneComposer(
            scene,
            SceneRenderServices.Empty with
            {
                Decoders = decoders,
            },
            disableResourceShare: true,
            forceOriginalSource: true
        );
        composer.Compose(new TimeRange(time, MediaTime.FromFrames(1, scene.GetFrameRate())))?.Dispose();
        return new Drawn(picture, [.. read.Select(Name)], fed);
    }

    private static Scene NewScene() => new(64, 32, string.Empty);

    private static CrossDissolveTransition Transition() => new() { Duration = { Value = MediaTime.FromSeconds(1) } };

    // A transition on the outgoing clip runs before the cut, one on the incoming clip after it, and two across it.
    private static void Dissolve(Element outgoing, Element incoming, Placement placement)
    {
        if (placement != Placement.AfterTheCut)
            outgoing.ExitTransition.Value = Transition();
        if (placement != Placement.BeforeTheCut)
            incoming.EnterTransition.Value = Transition();
    }

    private static DrawableGroup Group() => new();

    private Element Add(Scene scene, EngineObject obj, int layer, double start, double end, int imports = 1)
    {
        var element = new Element
        {
            ZIndex = { Value = layer },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(end - start) },
            Uri = new Uri(Path.Combine(_root, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(obj);
        if (obj is DrawableGroup)
            ((PortalObject)element.Objects[0]).Count.Value = imports;
        scene.Children.Add(element);
        return element;
    }

    // Each clip reads a file of its own, so the files that were opened name the clips that were drawn.
    private SourceVideo Video(string name)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(EmptyFile($"{name}-test-video-64x32@30_1f300.testvideo")));
        var video = new SourceVideo();
        video.Source.Value = source;
        return video;
    }

    private SourceSound Sound(string name)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(EmptyFile($"{name}-test-audio-44100_2_10000.testaudio")));
        var sound = new SourceSound();
        sound.Source.Value = source;
        return sound;
    }

    private string EmptyFile(string fileName)
    {
        string path = Path.Combine(_root, fileName);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static string Name(string path) => Path.GetFileName(path).Split("-test-")[0];

    private sealed record Drawn(HashSet<string> Picture, HashSet<string> Sound, HashSet<EngineObject> Fed);

    // From and To are frame numbers; a range ends before To, and a frame alone is both.
    private sealed record Difference(string What, int From, int To);

    private sealed class RecordingDecoderInfo(HashSet<string> opened, HashSet<string> read) : IDecoderInfo
    {
        private readonly TestDecoderInfo _decoder = new();

        public string Name => _decoder.Name;

        public MediaReader? Open(string file, MediaOptions options)
        {
            opened.Add(file);
            return _decoder.Open(file, options) is { } reader ? new RecordingReader(reader, file, read) : null;
        }

        public bool IsSupported(string file) => _decoder.IsSupported(file);

        public IEnumerable<string> VideoExtensions() => _decoder.VideoExtensions();

        public IEnumerable<string> AudioExtensions() => _decoder.AudioExtensions();
    }

    private sealed class RecordingReader(MediaReader reader, string file, HashSet<string> read) : MediaReader
    {
        public override VideoStreamInfo VideoInfo => reader.VideoInfo;

        public override AudioStreamInfo AudioInfo => reader.AudioInfo;

        public override bool HasVideo => reader.HasVideo;

        public override bool HasAudio => reader.HasAudio;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image) =>
            reader.ReadVideo(frame, out image);

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            read.Add(file);
            return reader.ReadAudio(start, length, out sound);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                reader.Dispose();
            base.Dispose(disposing);
        }
    }
}
