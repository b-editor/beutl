using System.Diagnostics.CodeAnalysis;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public sealed class ExportSourceValidatorTests
{
    private static readonly TimeRange s_wholeScene = new(MediaTime.Zero, MediaTime.FromSeconds(10));

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void GetMissingPaths_ReturnsMissingSourcesReferencedByScene()
    {
        string existingPath = Path.Combine(_root, "existing.mov");
        string missingPath = Path.Combine(_root, "missing.mov");
        File.WriteAllBytes(existingPath, [1]);

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        scene.Children.Add(CreateVideoElement(_root, existingPath));
        scene.Children.Add(CreateVideoElement(_root, missingPath));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingPath }));
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void CollectRenderableSources_OnlyChecksEnabledExportPasses(bool video, bool audio)
    {
        string missingVideo = Path.Combine(_root, "missing.mov");
        string missingSound = Path.Combine(_root, "missing.wav");
        var scene = new Scene(1920, 1080, string.Empty);
        scene.Children.Add(CreateVideoElement(_root, missingVideo));
        scene.Children.Add(CreateSoundElement(_root, missingSound));

        var paths = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, video, audio);

        Assert.Multiple(() =>
        {
            Assert.That(paths.Contains(missingVideo), Is.EqualTo(video));
            Assert.That(paths.Contains(missingSound), Is.EqualTo(audio));
        });
    }

    [TestCase(0, 1)]
    [TestCase(-4, 1)]
    [TestCase(4, -1)]
    [TestCase(1, 0)]
    [TestCase(0, 0)]
    public void CollectRenderableSources_RejectsInvalidVideoRatesBeforeWalkingSources(long numerator, long denominator)
    {
        var scene = new Scene(64, 32, string.Empty);
        var rate = new Rational(numerator, denominator);
        // Even an empty scene must reject an invalid video rate before portal sampling can begin.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, true, false, rate));

        string path = Path.Combine(_root, "audio-only.wav");
        scene.Children.Add(CreateSoundElement(_root, path));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, false, true, rate),
            Is.EquivalentTo(new[] { path }), "an unused video setting must not block audio-only output");
    }

    [TestCase(4, 1)]
    [TestCase(-4, -1)]
    [TestCase(24000, 1001)]
    public void CollectRenderableSources_AcceptsPositiveFiniteVideoRates(long numerator, long denominator)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Expression = new StringExpression<int>("1");

        Assert.That(ExportSourceValidator.CollectRenderableSources(
            scene, s_wholeScene, true, false, new Rational(numerator, denominator)), Is.EquivalentTo(new[] { path }));
    }

    [TestCase(false, false, MatteSourceKind.Layer)]
    [TestCase(false, true, MatteSourceKind.Layer)]
    [TestCase(true, false, MatteSourceKind.Layer)]
    [TestCase(true, true, MatteSourceKind.Layer)]
    [TestCase(false, false, MatteSourceKind.Above)]
    [TestCase(false, true, MatteSourceKind.Below)]
    [TestCase(true, false, MatteSourceKind.Below)]
    [TestCase(true, true, MatteSourceKind.Above)]
    public void MatteSources_FollowSoloTargets_AndSkipUnusedHiddenGraphics(bool nested, bool singleFrame, MatteSourceKind kind)
    {
        string required = Path.Combine(_root, "matte.png");
        string unused = Path.Combine(_root, "unused.png");
        var scene = new Scene(64, 32, string.Empty);
        Element matte = CreateImageElement(_root, required);
        matte.ZIndex.Value = kind == MatteSourceKind.Below ? 2 : 0;
        matte.IsVisibleInOutput.Value = false;
        Element hidden = CreateImageElement(_root, unused);
        hidden.ZIndex.Value = 3;
        hidden.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape());
        target.ZIndex.Value = 1;
        target.MatteSourceKind.Value = kind;
        target.MatteSourceZIndex.Value = 0;
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Children.AddRange([matte, target, hidden]);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } });
        Scene root = scene;
        if (nested)
        {
            root = new Scene(64, 32, string.Empty);
            var embedded = new SceneDrawable();
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            root.Children.Add(ElementWith(_root, embedded));
        }

        IReadOnlySet<string> Collect() => singleFrame
            ? ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)
            : ExportSourceValidator.CollectRenderableSources(root, s_wholeScene);

        Assert.That(Collect(), Is.EquivalentTo(new[] { required }));
        scene.Layers[0].IsSolo.Value = false;
        target.MatteMode.Value = MatteMode.None;
        Assert.That(Collect(), Is.Empty, "unused hidden graphics do not block export or Save Frame");
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = matte.ZIndex.Value }, IsVideoMuted = { Value = true } });
        Assert.That(Collect(), Is.Empty, "matte sources still obey video mute");
    }

    [TestCase(MatteSourceKind.Above, false)]
    [TestCase(MatteSourceKind.Below, true)]
    public void RelativeMatteSources_FollowTimeWindowsAndTheOutputFrameGrid(MatteSourceKind kind, bool nested)
    {
        var scene = new Scene(64, 32, string.Empty);
        int direction = kind == MatteSourceKind.Above ? -1 : 1;
        string nearPath = Path.Combine(_root, "nearest.png");
        string farPath = Path.Combine(_root, "farther.png");
        Element near = CreateImageElement(_root, nearPath);
        near.ZIndex.Value = 6 + direction * 2;
        near.Start.Value = MediaTime.FromSeconds(1);
        Element far = CreateImageElement(_root, farPath);
        far.ZIndex.Value = 6 + direction * 5;
        far.Length.Value = MediaTime.FromSeconds(4);
        Element unused = CreateImageElement(_root, Path.Combine(_root, "never-selected.png"));
        unused.ZIndex.Value = 6 + direction * 8;
        unused.Length.Value = MediaTime.FromSeconds(4);
        near.IsVisibleInOutput.Value = far.IsVisibleInOutput.Value = unused.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(4));
        target.ZIndex.Value = 6;
        target.MatteSourceKind.Value = kind;
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Children.AddRange([target, near, far, unused]);
        Scene root = nested ? EmbedScene(scene) : scene;

        foreach (double time in new[] { 0, 1, 2 })
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)),
                Is.EquivalentTo(new[] { time == 1 ? nearPath : farPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(1, 1)),
            Is.EquivalentTo(new[] { nearPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 3)),
            Is.EquivalentTo(new[] { nearPath, farPath }));

        near.Start.Value = MediaTime.FromSeconds(0.125);
        near.Length.Value = MediaTime.FromSeconds(0.075);
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(0.125)),
            Is.EquivalentTo(new[] { nearPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1), true, false, new Rational(4)),
            Is.EquivalentTo(new[] { farPath }), "the nearest clip exists only between output frames");

        if (nested)
        {
            var embedded = (SceneDrawable)root.Children[0].Objects[0];
            root.Children[0].Objects.Add(new DrawableTimeController
            {
                Target = { Value = embedded },
                OffsetPosition = { Value = MediaTime.FromSeconds(0.125) },
            });
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1), true, false, new Rational(4)),
                Is.EquivalentTo(new[] { nearPath, farPath }), "a remapped full walk retains every reachable source interval");
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void MattePortals_FollowHiddenInputsWithinTheConsumerWindow(bool nested, bool singleFrame)
    {
        string required = Path.Combine(_root, "portal-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element target = ElementWith(_root, new RectShape());
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 1;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject { Count = { Value = 1 } };
        Element matte = ElementWith(_root, portal);
        matte.ZIndex.Value = 1;
        matte.IsVisibleInOutput.Value = false;
        Element video = CreateVideoElement(_root, required);
        video.ZIndex.Value = 2;
        video.IsVisibleInOutput.Value = false;
        Element late = CreateVideoElement(_root, Path.Combine(_root, "late.mov"));
        late.ZIndex.Value = 2;
        late.Start.Value = MediaTime.FromSeconds(3);
        late.IsVisibleInOutput.Value = false;
        Element unused = CreateVideoElement(_root, Path.Combine(_root, "outside-portal.mov"));
        unused.ZIndex.Value = 4;
        unused.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([target, matte, video, late, unused]);
        var solo = new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } };
        scene.Layers.Add(solo);
        Scene root = scene;
        if (nested)
        {
            root = new Scene(64, 32, string.Empty);
            var embedded = new SceneDrawable();
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            root.Children.Add(ElementWith(_root, embedded));
        }

        IReadOnlySet<string> Collect() => singleFrame
            ? ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)
            : ExportSourceValidator.CollectRenderableSources(root, s_wholeScene);

        Assert.That(ExportSourceValidator.GetMissingPaths(Collect()), Is.EqualTo(new[] { required }));
        portal.Count.Value = 0;
        Assert.That(Collect(), Is.Empty);
        portal.Count.Value = 1;
        portal.IsEnabled.Value = false;
        Assert.That(Collect(), Is.Empty);
        portal.IsEnabled.Value = true;
        var muted = new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } };
        scene.Layers.Add(muted);
        Assert.That(Collect(), Is.Empty);
        muted.IsVideoMuted.Value = false;

        Element inner = ElementWith(_root, new PortalObject { Count = { Value = 1 } });
        inner.ZIndex.Value = 2;
        inner.IsVisibleInOutput.Value = false;
        video.ZIndex.Value = 3;
        scene.Children.Add(inner);
        Assert.That(Collect(), Is.EquivalentTo(new[] { required }), "nested portals retain the matte context");

        target.MatteMode.Value = MatteMode.None;
        solo.IsSolo.Value = false;
        matte.IsVisibleInOutput.Value = true;
        Assert.That(Collect(), Is.Empty, "output portals still skip hidden inputs");
    }

    [TestCase(0, 1, false)]
    [TestCase(1, 0, false)]
    [TestCase(0, 1, true)]
    [TestCase(1, 0, true)]
    public void MattePortalCount_UsesTheExpressionInsteadOfTheStoredValue(int stored, int effective, bool nested)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Value = stored;
        portal.Count.Expression = new StringExpression<int>(effective.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Scene root = nested ? EmbedScene(scene) : scene;
        string[] expected = effective == 0 ? [] : [path];

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(0.25)),
            Is.EquivalentTo(expected));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1)),
            Is.EquivalentTo(expected));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void HeldTransitionSides_UseFrameTimeForMatteDependencies(bool incomingHeld, bool nested)
    {
        string path = Path.Combine(_root, "transition-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element outgoing = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(2));
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        Element consumer = incomingHeld ? incoming : outgoing;
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        var transition = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        if (incomingHeld) outgoing.ExitTransition.Value = transition;
        else incoming.EnterTransition.Value = transition;
        Element matte = CreateVideoElement(_root, path);
        matte.ZIndex.Value = 1;
        matte.Start.Value = MediaTime.FromSeconds(incomingHeld ? 0 : 2);
        matte.Length.Value = MediaTime.FromSeconds(2);
        matte.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([outgoing, incoming, matte]);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        Scene root = nested ? EmbedScene(scene) : scene;
        double time = incomingHeld ? 1.75 : 2.25;

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(time, 0.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(incomingHeld ? 0.75 : 3)), Is.Empty);
        consumer.IsVisibleInOutput.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)), Is.Empty);
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(true, 0.125)]
    public void MattePortalCount_UsesTheExportFrameGridAcrossClippedAndReferencedWindows(bool nested, double offset)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        double start = nested ? 3 : 1;
        scene.Start.Value = MediaTime.FromSeconds(start);
        foreach (Element element in scene.Children) element.Start.Value = MediaTime.FromSeconds(start + offset + 0.01);
        portal.Count.Expression = new StringExpression<int>(nested
            ? "Time >= 0.10 && Time < 0.20 ? 1 : 0" : "Time >= 0.20 && Time < 0.30 ? 1 : 0");
        scene.Children[2].Start.Value = MediaTime.FromSeconds(start + offset + (nested ? 0.15 : 0.25));
        scene.Children[2].Length.Value = MediaTime.FromSeconds(0.01);
        Scene root = nested ? EmbedScene(scene) : scene;
        if (nested)
        {
            root.Children[0].Start.Value = MediaTime.FromSeconds(0.1);
            ((SceneDrawable)root.Children[0].Objects[0]).OffsetPosition.Value = MediaTime.FromSeconds(offset);
        }
        TimeRange range = TimeRange.FromSeconds(nested ? 0 : 1, 1);

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(4, 1)),
            Is.EquivalentTo(new[] { path }), "the source is needed by the interior frame, not either range endpoint");
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(2, 1)),
            Is.Empty, "the lower export rate never samples the portal's active input");
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(nested ? 0.25 : 1.25)),
            Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(nested ? 0.5 : 1.5)), Is.Empty);

        portal.Count.Expression = new StringExpression<int>("1");
        scene.Children[2].Start.Value = MediaTime.FromSeconds(start + offset + (nested ? 0.18 : 0.30));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(4, 1)), Is.Empty,
            "a missing input active only between output frames is unused even when successive counts are equal");
    }

    // At 59 fps a frame is not a whole number of flicks. The export is at frame 15 on its second frame from frame 14, not a
    // flick short of it (#6293), so it draws a source that starts on frame 15 and ends before frame 16.
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void MatteAndPortalSources_AreAskedForAtTheExportFrameTimes(bool nested, bool throughPortal)
    {
        var rate = new Rational(59);
        string path = Path.Combine(_root, "from-frame-15.mov");
        // A nested scene's frames are those of the export, moved by whole flicks.
        MediaTime offset = nested ? new MediaTime(1000) : MediaTime.Zero;
        var scene = new Scene(64, 32, string.Empty) { FrameRate = { Value = rate } };
        Element consumer = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(2));
        consumer.ZIndex.Value = 5;
        consumer.MatteMode.Value = MatteMode.Alpha;
        Element video = CreateVideoElement(_root, path);
        video.Start.Value = MediaTime.FromFrames(15, rate) + offset;
        video.Length.Value = new MediaTime(MediaTime.FromFrames(1, rate).Flicks / 2);
        video.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([consumer, video]);
        if (throughPortal)
        {
            consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
            consumer.MatteSourceZIndex.Value = 1;
            var portal = new PortalObject { Count = { Value = 1 } };
            portal.Count.Expression = new StringExpression<int>("1");
            Element matte = ElementWith(_root, portal, length: MediaTime.FromSeconds(2));
            matte.ZIndex.Value = 1;
            matte.IsVisibleInOutput.Value = false;
            scene.Children.Add(matte);
            video.ZIndex.Value = 2;
        }
        else
        {
            consumer.MatteSourceKind.Value = MatteSourceKind.Above;
            video.ZIndex.Value = 4;
        }

        Scene root = scene;
        if (nested)
        {
            root = new Scene(64, 32, string.Empty) { FrameRate = { Value = rate } };
            var drawable = new SceneDrawable { OffsetPosition = { Value = offset } };
            drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            root.Children.Add(ElementWith(_root, drawable, length: MediaTime.FromSeconds(2)));
        }

        root.Start.Value = MediaTime.FromFrames(14, rate);
        root.Duration.Value = MediaTime.FromSeconds(1);

        Assert.That(
            ExportSourceValidator.CollectRenderableSources(root, ExportRange.From(root), true, false, rate),
            Is.EquivalentTo(new[] { path }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RemappedMattePortals_KeepInputsBetweenUnmappedFrames(bool nested)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Expression = new StringExpression<int>("Time >= 0.125 && Time < 0.2 ? 1 : 0");
        Scene root = EmbedScene(scene);
        root.FrameRate.Value = new Rational(4);
        var embedded = (SceneDrawable)root.Children[0].Objects[0];
        if (nested)
        {
            var middle = new Scene(64, 32, string.Empty);
            var child = new SceneDrawable();
            child.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            middle.Children.Add(ElementWith(_root, child));
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, middle);
        }

        var controller = new DrawableTimeController
        {
            Target = { Value = embedded },
            OffsetPosition = { Value = MediaTime.FromSeconds(0.125) }
        };
        root.Children[0].Objects.Add(controller);
        TimeRange range = TimeRange.FromSeconds(0, 1);

        Assert.Multiple(() =>
        {
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero), Is.EquivalentTo(new[] { path }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.EquivalentTo(new[] { path }));
        });

        controller.IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty,
            "without the remap, the output's known frame grid never uses the input");
        controller.IsEnabled.Value = true;
        portal.Count.Expression = null;
        portal.Count.Value = 0;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty,
            "a stored count of zero imports nothing, including during a full walk");
        portal.Count.Value = 1;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.EquivalentTo(new[] { path }));
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } });
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty);
    }

    [TestCase(MatteSourceKind.Layer, false)]
    [TestCase(MatteSourceKind.Above, false)]
    [TestCase(MatteSourceKind.Below, true)]
    public void RemappedPortalInputs_FollowMatteMediaOutsideTheOriginalWindow(MatteSourceKind kind, bool nested)
    {
        string existing = Path.Combine(_root, "initial.mov");
        string missing = Path.Combine(_root, "remapped.mov");
        File.WriteAllBytes(existing, [1]);
        var scene = new Scene(64, 32, string.Empty);
        Element far = CreateVideoElement(_root, existing);
        far.ZIndex.Value = kind == MatteSourceKind.Below ? 10 : 0;
        far.IsVisibleInOutput.Value = false;
        Element near = CreateVideoElement(_root, missing);
        near.ZIndex.Value = kind == MatteSourceKind.Below ? 8 : 2;
        near.Start.Value = MediaTime.FromSeconds(1);
        near.Length.Value = MediaTime.FromSeconds(1);
        near.IsVisibleInOutput.Value = false;
        if (kind == MatteSourceKind.Layer)
        {
            var animation = new KeyFrameAnimation<VideoSource?>();
            foreach ((double time, string path) in new[] { (0.0, existing), (0.5, existing), (1.0, missing) })
                animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = MakeVideoSource(path) } });
            ((SourceVideo)far.Objects[0]).Source.SetKeyFrameAnimation(animation);
        }
        Element target = ElementWith(_root, new RectShape());
        target.ZIndex.Value = 5;
        target.MatteSourceKind.Value = kind;
        target.MatteSourceZIndex.Value = far.ZIndex.Value;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject { Count = { Value = 6 } };
        Element output = ElementWith(_root, portal);
        output.ZIndex.Value = -1;
        var controller = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(1) } };
        output.Objects.Add(controller);
        scene.Children.AddRange([output, far, near, target]);
        Scene root = nested ? EmbedScene(scene) : scene;
        TimeRange range = TimeRange.FromSeconds(0, 0.25);

        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)), Is.EqualTo(new[] { missing }));
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.EqualTo(new[] { missing }));
        controller.IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.Empty);
        controller.IsEnabled.Value = true;
        portal.Count.Value = 0;
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.Empty);
    }

    // The matte layer cuts at two seconds, and its outgoing side holds its last frame through the
    // transition. Its portal counts at that held time and imports only what that time covers: an input
    // that spans the cut plays at the frame's time, while one that starts at the cut belongs to the next side.
    [Test]
    public void HeldMattePortal_CountsAtItsHeldTimeAndImportsOnlyWhatThatTimeCovers()
    {
        var (scene, portal, path) = CreateMattePortalScene();
        scene.Children[0].Length.Value = MediaTime.FromSeconds(4);
        scene.Children[1].Length.Value = MediaTime.FromSeconds(2);
        scene.Children[2].Start.Value = MediaTime.FromSeconds(1);
        scene.Children[2].Length.Value = MediaTime.FromSeconds(3);
        Element next = CreateVideoElement(_root, Path.Combine(_root, "next-matte.mov"));
        next.ZIndex.Value = 3;
        next.Start.Value = MediaTime.FromSeconds(2);
        next.Length.Value = MediaTime.FromSeconds(2);
        next.IsVisibleInOutput.Value = false;
        scene.Children.Add(next);
        portal.Count.Expression = new StringExpression<int>("Time < 2 ? 2 : 0");
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.ZIndex.Value = 1;
        incoming.IsVisibleInOutput.Value = false;
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        scene.Children.Add(incoming);

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2.25, 0.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(3)), Is.Empty);
    }

    // The outgoing group holds its last frame past the cut while its portal still draws two inputs: one
    // that ended with it, held at the group's time, and one that spans the cut, drawn at the frame's time.
    // The renderer resolves both mattes at the frame's time, so only the files the mattes switch to at the
    // cut are required.
    [Test]
    public void HeldPortalInputs_ResolveTheirMattesAtTheFramesTime()
    {
        var scene = new Scene(64, 32, string.Empty);
        Element outgoing = ElementWith(_root, new PortalObject { Count = { Value = 2 } }, length: MediaTime.FromSeconds(2));
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        scene.Children.AddRange([outgoing, incoming]);
        string[] required = [];
        foreach ((string name, MediaTime length, int zIndex) in new[]
                 {
                     ("ended", MediaTime.FromSeconds(2), 1),
                     ("spanning", MediaTime.FromSeconds(4), 2),
                 })
        {
            Element input = ElementWith(_root, new RectShape(), length: length);
            input.ZIndex.Value = zIndex;
            input.MatteSourceKind.Value = MatteSourceKind.Layer;
            input.MatteSourceZIndex.Value = zIndex + 4;
            input.MatteMode.Value = MatteMode.Alpha;
            scene.Children.Add(input);
            foreach ((string clip, MediaTime start) in new[] { ("old", MediaTime.Zero), ("new", MediaTime.FromSeconds(2)) })
            {
                string path = Path.Combine(_root, $"{name}-{clip}-matte.mov");
                Element matte = CreateVideoElement(_root, path);
                matte.ZIndex.Value = zIndex + 4;
                matte.Start.Value = start;
                matte.Length.Value = MediaTime.FromSeconds(2);
                matte.IsVisibleInOutput.Value = false;
                scene.Children.Add(matte);
                if (clip == "new") required = [.. required, path];
            }
        }

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.25)), Is.EquivalentTo(required));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2.25, 0.25)), Is.EquivalentTo(required));
    }

    // Two backdrops meet at the cut over a layer that cuts with them, so each side takes that layer at its own
    // time: before the cut the incoming side holds the next shot's first frame, and past it the outgoing side
    // holds the previous shot's last frame. A boundary between a backdrop and anything else takes nothing.
    [Test]
    public void ABackdropPair_RequiresTheShotEachHeldSideTakes()
    {
        string previous = Path.Combine(_root, "previous-shot.mov");
        string next = Path.Combine(_root, "next-shot.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element previousShot = CreateVideoElement(_root, previous);
        previousShot.Length.Value = MediaTime.FromSeconds(2);
        Element nextShot = CreateVideoElement(_root, next);
        nextShot.Start.Value = MediaTime.FromSeconds(2);
        nextShot.Length.Value = MediaTime.FromSeconds(2);
        Element outgoing = ElementWith(_root, new SourceBackdrop(), length: MediaTime.FromSeconds(2));
        outgoing.ZIndex.Value = 1;
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        Element incoming = ElementWith(_root, new SourceBackdrop(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.ZIndex.Value = 1;
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        scene.Children.AddRange([previousShot, nextShot, outgoing, incoming]);

        Assert.Multiple(() =>
        {
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1.9)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(1.75, 0.25)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2, 0.25)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.5)), Is.EquivalentTo(new[] { next }));
        });

        incoming.Objects[0].IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1.9)), Is.EquivalentTo(new[] { previous }));

        // Hidden from the output, the incoming backdrop draws nothing either, so past the cut the outgoing side
        // holds no shot of its own.
        incoming.Objects[0].IsEnabled.Value = true;
        incoming.IsVisibleInOutput.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2, 0.25)), Is.EquivalentTo(new[] { next }));
    }

    [Test]
    public void MattePortalCount_FollowsAnAnimatedPropertyReference()
    {
        var (scene, portal, path) = CreateMattePortalScene();
        var shape = (RectShape)scene.Children[0].Objects[0];
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 1 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 0 } });
        shape.Width.SetKeyFrameAnimation(animation);
        portal.Count.Expression = new StringExpression<int>($"(int)GetProperty<float>(\"{shape.Id.Value}.Width\")");

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(0.25)), Is.Empty);
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(0.5)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(0, 1)), Is.EquivalentTo(new[] { path }));
    }

    private (Scene Scene, PortalObject Portal, string Path) CreateMattePortalScene()
    {
        string path = Path.Combine(_root, "expression-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element target = ElementWith(_root, new RectShape());
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 1;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject();
        Element matte = ElementWith(_root, portal);
        matte.ZIndex.Value = 1;
        matte.IsVisibleInOutput.Value = false;
        Element video = CreateVideoElement(_root, path);
        video.ZIndex.Value = 2;
        video.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([target, matte, video]);
        return (scene, portal, path);
    }

    private Scene EmbedScene(Scene child)
    {
        var root = new Scene(64, 32, string.Empty);
        var drawable = new SceneDrawable();
        drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, child);
        root.Children.Add(ElementWith(_root, drawable, length: MediaTime.FromSeconds(10)));
        return root;
    }

    // A SceneDrawable renders only the referenced scene's graphics (SceneDrawable.EvaluateGraphics), so
    // a missing image inside it blocks export, but an audio-only Sound the video render never opens must
    // not — even for a full export. A SceneSound (below) is what pulls that scene's audio.
    [Test]
    public void GetMissingPaths_GraphicallyEmbeddedScene_ReportsImageButNotAudioOnlySound()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingImage }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MatteSources_UseTheConsumerWindow_WithoutHidingAudioOrRecursingCycles(bool cyclic)
    {
        string required = Path.Combine(_root, "early.png");
        string audio = Path.Combine(_root, "hidden.wav");
        var scene = new Scene(64, 32, string.Empty);
        Element early = CreateImageElement(_root, required);
        early.Length.Value = MediaTime.FromSeconds(1);
        early.IsVisibleInOutput.Value = false;
        Element late = CreateImageElement(_root, Path.Combine(_root, "late.png"));
        late.Start.Value = MediaTime.FromSeconds(3);
        late.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(1));
        target.ZIndex.Value = 1;
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 0;
        target.MatteMode.Value = MatteMode.Alpha;
        if (cyclic)
        {
            early.MatteSourceKind.Value = MatteSourceKind.Layer;
            early.MatteSourceZIndex.Value = 1;
            early.MatteMode.Value = MatteMode.Alpha;
        }
        Element sound = CreateSoundElement(_root, audio);
        sound.ZIndex.Value = 2;
        sound.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([early, late, target, sound]);
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene),
            Is.EquivalentTo(new[] { required, audio }));
    }

    // An embed renders the referenced scene from its own window start, so a clip before that window is
    // never composed and its missing file must not block export.
    [Test]
    public void CollectRenderableSources_GraphicallyEmbeddedSceneWithStart_ExcludesPreWindowClips()
    {
        string beforeWindow = Path.Combine(_root, "before.png");
        string insideWindow = Path.Combine(_root, "inside.png");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
        };
        childScene.Children.Add(CreateImageElement(_root, beforeWindow));
        Element inside = CreateImageElement(_root, insideWindow);
        inside.Start.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(inside);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable, length: MediaTime.FromSeconds(10)));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { insideWindow }));
    }

    // A SceneSound renders only the referenced scene's audio (SceneSound.EvaluateAudio), so its missing
    // sound blocks export while the scene's graphics-only image, which this embed never renders, does not.
    [Test]
    public void GetMissingPaths_AudiallyEmbeddedScene_ReportsSoundButNotGraphicsOnlyImage()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneSound));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingSound }));
    }

    // Same as the graphics case: an audio embed composes the referenced scene from its own window
    // start, so a sound clip before it must not be preflighted.
    [Test]
    public void CollectRenderableSources_AudiallyEmbeddedSceneWithStart_ExcludesPreWindowClips()
    {
        string beforeWindow = Path.Combine(_root, "before.mp3");
        string insideWindow = Path.Combine(_root, "inside.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
        };
        childScene.Children.Add(CreateSoundElement(_root, beforeWindow));
        Element inside = CreateSoundElement(_root, insideWindow);
        inside.Start.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(inside);

        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneSound, length: MediaTime.FromSeconds(10)));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { insideWindow }));
    }

    // A disabled element never renders (SceneCompositor.SortLayers gates on IsEnabled), so its missing
    // original must not block export of the rest of the scene.
    [Test]
    public void CollectRenderableSources_SkipsDisabledElement()
    {
        string missingPath = Path.Combine(_root, "missing.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element disabled = CreateVideoElement(_root, missingPath);
        disabled.IsEnabled.Value = false;
        scene.Children.Add(disabled);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.Empty);
    }

    // An element whose time range does not intersect the exported range never renders, so its missing
    // original must not block export.
    [Test]
    public void CollectRenderableSources_SkipsOutOfRangeElement()
    {
        string missingPath = Path.Combine(_root, "missing.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element outOfRange = CreateVideoElement(_root, missingPath);
        outOfRange.Start.Value = MediaTime.FromSeconds(20);
        scene.Children.Add(outOfRange);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.Empty);
    }

    // The single-frame overload includes only elements whose range contains the frame time — the
    // save-frame preflight must not block on sources that are absent at the current frame.
    [Test]
    public void CollectRenderableSources_SingleFrame_OnlyIncludesElementsAtThatTime()
    {
        string atFrame = Path.Combine(_root, "at-frame.mov");
        string laterOnly = Path.Combine(_root, "later-only.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element visible = CreateVideoElement(_root, atFrame);
        visible.Start.Value = MediaTime.Zero;
        visible.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(visible);

        Element later = CreateVideoElement(_root, laterOnly);
        later.Start.Value = MediaTime.FromSeconds(5);
        later.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(later);

        IReadOnlySet<string> referenced =
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1));

        Assert.That(referenced, Is.EquivalentTo(new[] { atFrame }));
    }

    // A disabled clip inside a referenced scene never renders (SceneCompositor.SortLayers gates
    // on IsEnabled within the referenced scene too), so its missing original must not block export while
    // an enabled sibling's missing original still does.
    [Test]
    public void CollectRenderableSources_SkipsDisabledElementInReferencedScene()
    {
        string missingEnabled = Path.Combine(_root, "enabled.png");
        string missingDisabled = Path.Combine(_root, "disabled.png");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingEnabled));
        Element disabled = CreateImageElement(_root, missingDisabled);
        disabled.IsEnabled.Value = false;
        childScene.Children.Add(disabled);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingEnabled }));
    }

    // An enabled element can hold a disabled object; the render path (Element.CollectObjects)
    // skips disabled objects before opening media, so a missing file on a disabled object must not
    // block export even though its owning element renders.
    [Test]
    public void CollectRenderableSources_SkipsDisabledObjectInEnabledElement()
    {
        string enabledMissing = Path.Combine(_root, "enabled.mov");
        string disabledMissing = Path.Combine(_root, "disabled.mov");

        SourceVideo enabled = VideoDrawable(enabledMissing);
        SourceVideo disabled = VideoDrawable(disabledMissing);
        disabled.IsEnabled.Value = false;
        Element element = ElementWith(_root, enabled);
        element.AddObject(disabled);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { enabledMissing }));
    }

    // Save-frame renders graphics only (EvaluateGraphics filters CompositionTarget.Audio via
    // Element.CollectObjects), so a missing audio original must not block a still image; a full export
    // (which composes audio) still requires it.
    [Test]
    public void CollectRenderableSources_SingleFrame_ExcludesAudioSourcesButExportIncludesThem()
    {
        string missingVideo = Path.Combine(_root, "missing.mov");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(CreateVideoElement(_root, missingVideo));
        scene.Children.Add(CreateSoundElement(_root, missingSound));

        IReadOnlyList<string> frame = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.Zero));
        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.Multiple(() =>
        {
            Assert.That(frame, Is.EqualTo(new[] { missingVideo }));
            Assert.That(export, Is.EquivalentTo(new[] { missingVideo, missingSound }));
        });
    }

    // Export renders [Scene.Start, Scene.Start + Duration); a preflight range that starts at
    // Scene.Start includes clips in the exported segment and excludes ones entirely before it.
    [Test]
    public void CollectRenderableSources_RangeStartingAtSceneStart_TracksExportedSegment()
    {
        string beforeStart = Path.Combine(_root, "before.mov");
        string inSegment = Path.Combine(_root, "in-segment.mov");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element before = CreateVideoElement(_root, beforeStart);
        before.Start.Value = MediaTime.Zero;
        before.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(before);
        Element inside = CreateVideoElement(_root, inSegment);
        inside.Start.Value = MediaTime.FromSeconds(5);
        inside.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(inside);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(
                scene, new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(5))));

        Assert.That(missing, Is.EqualTo(new[] { inSegment }));
    }

    // An animated Source keyframe is filtered to the render window. For an object value the animator
    // samples the NEXT keyframe's value, so the middle key (missing) governs (0s, 5s]: a window inside
    // that span requires it, while a window entirely after it (sampling the later key) must not.
    [Test]
    public void CollectRenderableSources_FiltersAnimatedSourceKeyframesToRenderWindow()
    {
        string startExisting = Path.Combine(_root, "start.mov");
        string midMissing = Path.Combine(_root, "mid.mov");
        string endExisting = Path.Combine(_root, "end.mov");
        File.WriteAllBytes(startExisting, [1]);
        File.WriteAllBytes(endExisting, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(startExisting) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(midMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(endExisting) } });
        drawable.Source.SetKeyFrameAnimation(animation);

        Element element = ElementWith(_root, drawable, length: MediaTime.FromSeconds(15));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        // [0s, 3s) is inside the mid key's [0s, 5s) span → the missing mid file is required.
        IReadOnlyList<string> inMidSpan = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(3))));
        // [6s, 10s) samples only the end key → the mid file is not required.
        IReadOnlyList<string> afterMid = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4))));

        Assert.Multiple(() =>
        {
            Assert.That(inMidSpan, Is.EqualTo(new[] { midMissing }));
            Assert.That(afterMid, Is.Empty);
        });
    }

    // The visited-scene set is keyed by (scene, target): the same scene embedded once as a
    // SceneDrawable (Graphics) and once as a SceneSound (Audio) must have BOTH facets preflighted, so
    // a Graphics visit must not suppress the Audio one (or vice versa).
    [Test]
    public void GetMissingPaths_SameSceneAsDrawableAndSound_ReportsBothFacets()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneDrawable = new SceneDrawable();
        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));
        scene.Children.Add(ElementWith(_root, sceneSound));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EquivalentTo(new[] { missingImage, missingSound }));
    }

    // A SoundGroup renders its child Sounds through SoundGroup.Compose (the audio analogue of a
    // DrawableGroup), so a missing original nested in one must be preflighted, not surface at encode.
    [Test]
    public void GetMissingPaths_ReportsMissingSoundNestedInSoundGroup()
    {
        string missingSound = Path.Combine(_root, "missing.mp3");

        var group = new SoundGroup();
        group.Children.Add(SoundDrawable(missingSound));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, group));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { missingSound }));
    }

    // Global-clock keyframes use scene time, not element-local time, so a source key sampled inside the
    // exported interval must not be dropped by subtracting the element start; it must still block export.
    [Test]
    public void CollectRenderableSources_GlobalClockAnimatedSource_NotDroppedByLocalWindow()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingAtGlobal12 = Path.Combine(_root, "missing.mov");
        File.WriteAllBytes(existing, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(11) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(12) }, Value = { Value = MakeVideoSource(missingAtGlobal12) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(13) }, Value = { Value = MakeVideoSource(existing) } });
        drawable.Source.SetKeyFrameAnimation(animation);

        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(10), MediaTime.FromSeconds(10));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(10), MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.EqualTo(new[] { missingAtGlobal12 }));
    }

    // When a property is animated by keyframes, the render samples the animation, not the base
    // Value, so a stale missing base must not block export while the keyframed values exist.
    [Test]
    public void CollectRenderableSources_AnimatedProperty_DoesNotReportOverriddenBaseValue()
    {
        string missingBase = Path.Combine(_root, "old-base.mov");
        string keyframed = Path.Combine(_root, "keyframed.mov");
        File.WriteAllBytes(keyframed, [1]);

        var drawable = new SourceVideo();
        drawable.Source.Value = MakeVideoSource(missingBase);
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(keyframed) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.Empty);
    }

    // The outgoing key governs the left-open span (-inf, 0s] and the incoming key takes over on (0s, +inf),
    // so an export window at [5s, 10s) samples only the incoming key and must not report the outgoing file.
    [Test]
    public void CollectRenderableSources_SourceSwitchExactlyAtWindowStart_DropsOutgoingKeyframe()
    {
        string outgoingMissing = Path.Combine(_root, "outgoing.mov");
        string incoming = Path.Combine(_root, "incoming.mov");
        File.WriteAllBytes(incoming, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(outgoingMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(incoming) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        // Export [5s, 10s): the outgoing key governs (-inf, 0s] and is not sampled, so it must be dropped.
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(5))));

        Assert.That(missing, Is.Empty);
    }

    // A DrawableDecorator renders its children at the same composition time, so the render window still
    // maps directly — an out-of-window animated keyframe under a decorator must be dropped, not reported.
    [Test]
    public void CollectRenderableSources_AnimatedSourceInDecorator_FiltersToRenderWindow()
    {
        string oldMissing = Path.Combine(_root, "old.mov");
        string newExisting = Path.Combine(_root, "new.mov");
        File.WriteAllBytes(newExisting, [1]);

        var child = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(oldMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(newExisting) } });
        child.Source.SetKeyFrameAnimation(animation);
        var decorator = new DrawableDecorator();
        decorator.Children.Add(child);
        Element element = ElementWith(_root, decorator);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4))));

        Assert.That(missing, Is.Empty);
    }

    // Node-graph input-port animations must honour the render window too: an out-of-window keyframe on
    // a VideoSourceNode input must be dropped, so a since-replaced file it references cannot block export.
    [Test]
    public void CollectRenderableSources_AnimatedNodeGraphInput_FiltersToRenderWindow()
    {
        string oldMissing = Path.Combine(_root, "old.mov");
        string newExisting = Path.Combine(_root, "new.mov");
        File.WriteAllBytes(newExisting, [1]);

        var node = new VideoSourceNode();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(oldMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(newExisting) } });
        ((IAnimatablePropertyAdapter<VideoSource?>)node.Source.Property!).Animation = animation;
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4))));

        Assert.That(missing, Is.Empty);
    }

    // A rendered source nested inside an EngineObject-valued property (a Shape's Fill ImageBrush holding
    // ImageBrush.Source) is opened at render, so a missing such file must be preflighted, not slip past.
    [Test]
    public void CollectRenderableSources_ReportsMissingSourceInsideBrushProperty()
    {
        string missingImage = Path.Combine(_root, "brush.png");

        var brush = new ImageBrush();
        var imageSource = new ImageSource();
        imageSource.ReadFrom(new Uri(missingImage));
        brush.Source.Value = imageSource;
        var shape = new RectShape();
        shape.Fill.Value = brush;
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, shape));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { missingImage }));
    }

    // The objects of a 3D scene and the parameters of a script are in lists.
    [Test]
    public void CollectRenderableSources_ReachesObjectsInLists()
    {
        var world = new Scene3D();
        world.Objects.Add(new Group3D
        {
            Children =
            {
                new Cube3D { Material = { Value = new UnlitMaterial { ColorMap = { Value = new ImageTextureSource { Source = { Value = Image("material.png") } } } } } },
            },
        });
        world.Objects.Add(new DrawableObject3D { Children = { Picture("board.png") } });
        world.Objects.Add(new Extrusion3D { Children = { new DrawableGroup { Children = { Picture("logo.png") } } } });
        world.Objects.Add(new DrawableObject3D { IsEnabled = { Value = false }, Children = { Picture("hidden.png") } });
        var script = new CSharpScriptDrawable
        {
            Parameters =
            {
                new ImageScriptParameter { Value = { Value = Image("parameter.png") } },
                new ImageScriptParameter { IsEnabled = { Value = false }, Value = { Value = Image("off.png") } },
            },
        };
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, world));
        scene.Children.Add(ElementWith(_root, script));

        IReadOnlySet<string> sources = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);

        Assert.That(sources.Select(Path.GetFileName), Is.EquivalentTo(new[] { "material.png", "board.png", "logo.png", "parameter.png", "off.png" }), "a script reads its parameters in any case");

        SourceImage Picture(string name) => new() { Source = { Value = Image(name) } };

        ImageSource Image(string name)
        {
            var source = new ImageSource();
            source.ReadFrom(new Uri(Path.Combine(_root, name)));
            return source;
        }
    }

    // A single-frame preflight is a point sample, not an empty half-open window. GetPreviousAndNextKeyFrame
    // makes a key active on the left-open span (previous key time, this key time], so at t=5s the middle
    // key b is sampled (b's span is (0s, 5s]); the point sample must keep b, not treat it as an empty range.
    [Test]
    public void CollectRenderableSources_SingleFrameAtKeyframeTime_KeepsActiveKeyframe()
    {
        string a = Path.Combine(_root, "a.mov");
        string missingB = Path.Combine(_root, "b.mov");
        string c = Path.Combine(_root, "c.mov");
        File.WriteAllBytes(a, [1]);
        File.WriteAllBytes(c, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(a) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(missingB) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(c) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable, length: MediaTime.FromSeconds(15));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(5)));

        Assert.That(missing, Is.EqualTo(new[] { missingB }));
    }

    // A null-valued keyframe makes GetAnimatedValue fall back to the base Value, so the base
    // must not be suppressed as overridden — its missing file still blocks export.
    [Test]
    public void CollectRenderableSources_AnimationWithNullKeyframe_KeepsBaseSource()
    {
        string missingBase = Path.Combine(_root, "base.mov");

        var drawable = new SourceVideo();
        drawable.Source.Value = MakeVideoSource(missingBase);
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = null } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.EqualTo(new[] { missingBase }));
    }

    // The window handed to a SceneDrawable's referenced scene is already element-local (sceneWindow -
    // element.Start); subtracting sceneDrawable.Start again double-shifts it and drops in-window
    // keyframes for a non-zero-start element. The inner key at 2s sits inside the [0,10] local window
    // and must be reported — a double-subtraction would map the window to [-10,0] and drop it.
    [Test]
    public void CollectRenderableSources_NonZeroStartElement_ReferencedSceneWindowNotDoubleShifted()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingAt2s = Path.Combine(_root, "at-2s.mov");
        File.WriteAllBytes(existing, [1]);

        var childDrawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = MakeVideoSource(missingAt2s) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(8) }, Value = { Value = MakeVideoSource(existing) } });
        childDrawable.Source.SetKeyFrameAnimation(animation);
        Element childElement = ElementWith(_root, childDrawable, length: MediaTime.FromSeconds(10));
        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        childScene.Children.Add(childElement);

        var sceneDrawable = new SceneDrawable();
        Element outerElement = ElementWith(_root, sceneDrawable, MediaTime.FromSeconds(10), MediaTime.FromSeconds(10));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(outerElement);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(10), MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.EqualTo(new[] { missingAt2s }));
    }

    // A global-clock keyframe is sampled at scene time. For an object value the animator returns the
    // NEXT key's value, so a key governs (previous key time, this key time]; the last one holds to +inf.
    // A key whose span is entirely outside the exported scene-time window must be dropped.
    [Test]
    public void CollectRenderableSources_GlobalClockKeyframeOutsideSceneWindow_IsDropped()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingAtGlobal30 = Path.Combine(_root, "missing.mov");
        File.WriteAllBytes(existing, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(20) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(30) }, Value = { Value = MakeVideoSource(missingAtGlobal30) } });
        drawable.Source.SetKeyFrameAnimation(animation);

        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(5), MediaTime.FromSeconds(30));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        // Export [10s,12s]: the 30s global key governs (20s, +inf) — no exported frame samples it, so its
        // missing file must not block export.
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2))));

        Assert.That(missing, Is.Empty);
    }

    // Without clamping, an export window wider than the element maps to pre-Start (negative) local time
    // and keeps element-local keyframes never rendered. Element Start=10s, export [15s, 20s]: only local
    // [5s, 10s] renders. Unclamped, SubtractStart(10) on the scene window [0s, 20s] would give [-10s, 10s]
    // and pull in the local-0s key; clamping to the element's active interval first excludes it.
    [Test]
    public void CollectRenderableSources_LateStartingElement_WindowClampedToActiveInterval()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingEarly = Path.Combine(_root, "early.mov");
        File.WriteAllBytes(existing, [1]);

        // Element starts at scene 10s. Local-0s key governs (-inf, 0s]; local-3s key holds from (0s, 3s];
        // local-12s key holds from (3s, +inf). Only the last two are sampled inside local [5s, 10s].
        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(missingEarly) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(12) }, Value = { Value = MakeVideoSource(existing) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(10), MediaTime.FromSeconds(15));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(15), MediaTime.FromSeconds(5))));

        Assert.That(missing, Is.Empty);
    }

    // When a property carries an expression, IExpressionProperty.Evaluate evaluates the expression and never
    // samples the base or the animation, so a missing base/keyframe source must not block export while
    // the expression resolves to an existing source.
    [Test]
    public void CollectRenderableSources_ExpressionOverridesBaseAndAnimation()
    {
        string missingBase = Path.Combine(_root, "base.mov");
        string missingKey = Path.Combine(_root, "key.mov");
        string exprTarget = Path.Combine(_root, "expr.mov");
        File.WriteAllBytes(exprTarget, [1]);

        var referenced = new SourceVideo();
        referenced.Source.Value = MakeVideoSource(exprTarget);

        var drawable = new SourceVideo();
        drawable.Source.Value = MakeVideoSource(missingBase);
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(missingKey) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        drawable.Source.Expression = Beutl.Engine.Expressions.Expression.CreateReference<VideoSource>(referenced.Id.Value, "Source");

        Element referencedElement = ElementWith(_root, referenced);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(referencedElement);
        scene.Children.Add(element);

        // Windowed export: the expression wins, so the missing base/key must not block; only the resolved
        // (existing) expression target is opened.
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.Empty);
    }

    // A node-graph input on the global clock is sampled at scene time, so a global-clock source key
    // outside the exported scene window must be dropped, not fall back to a broad walk that blocks export.
    [Test]
    public void CollectRenderableSources_GlobalClockNodeInput_FilteredBySceneWindow()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingLate = Path.Combine(_root, "late.mov");
        File.WriteAllBytes(existing, [1]);

        var node = new VideoSourceNode();
        var animation = new KeyFrameAnimation<VideoSource?> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(20) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(30) }, Value = { Value = MakeVideoSource(missingLate) } });
        ((IAnimatablePropertyAdapter<VideoSource?>)node.Source.Property!).Animation = animation;
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(5), MediaTime.FromSeconds(30));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        // Export [10s, 12s]: the 30s global key governs scene (20s, +inf), never sampled, so its missing
        // file must not block export.
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2))));

        Assert.That(missing, Is.Empty);
    }

    // A referenced-scene child whose range does not intersect the exported window never renders (SortLayers
    // gates on Range.Intersects), so its direct missing source must not block export.
    [Test]
    public void CollectRenderableSources_ReferencedSceneChildOutsideWindow_IsSkipped()
    {
        string missingImage = Path.Combine(_root, "out-of-window.png");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        Element outOfWindow = CreateImageElement(_root, missingImage);
        outOfWindow.Start.Value = MediaTime.FromSeconds(30);
        outOfWindow.Length.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(outOfWindow);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        Element outer = ElementWith(_root, sceneDrawable);
        outer.Length.Value = MediaTime.FromSeconds(10);
        scene.Children.Add(outer);

        // Export [0s, 5s]: the referenced-scene child at 30s never composes, so its missing image is dropped.
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(5))));

        Assert.That(missing, Is.Empty);
    }

    [TestCase(-2, false, false)]
    [TestCase(-2, true, false)]
    [TestCase(0, false, false)]
    [TestCase(0, true, false)]
    [TestCase(2, false, false)]
    [TestCase(2, true, false)]
    [TestCase(2, true, true)]
    public void SceneDrawableOffset_SelectsTheRenderedMediaWindow(int offset, bool missingActive, bool expression)
    {
        var referenced = new Scene { Start = { Value = MediaTime.FromSeconds(5) }, Duration = { Value = MediaTime.FromSeconds(10) } };
        var paths = new Dictionary<int, string>();
        foreach (int position in new[] { -2, 0, 2 })
        {
            string path = Path.Combine(_root, $"at-{position}.mov");
            paths.Add(position, path);
            Element child = CreateVideoElement(_root, path);
            child.Start.Value = referenced.Start.Value + MediaTime.FromSeconds(position);
            referenced.Children.Add(child);
        }
        if (!missingActive) File.WriteAllBytes(paths[offset], [1]);
        var drawable = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(offset) } };
        if (expression) drawable.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(2)");
        var root = new Scene();
        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(10));
        root.Children.Add(element);
        drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, referenced);
        string[] expected = expression ? paths.Values.ToArray() : [paths[offset]];

        foreach (MediaTime duration in new[] { MediaTime.Zero, MediaTime.FromSeconds(1) })
        {
            var window = new TimeRange(element.Start.Value, duration);
            var sources = ExportSourceValidator.CollectRenderableSources(root, window, true, false);
            Assert.That(sources, Is.EquivalentTo(expected));
            Assert.That(ExportSourceValidator.GetMissingPaths(sources),
                Is.EquivalentTo(missingActive ? expected : Array.Empty<string>()));
            Assert.That(ProxySourceEnumerator.EnumerateFileSources(element, skipDisabledElements: true,
                renderTarget: CompositionTarget.Graphics, localRange: window.SubtractStart(element.Start.Value), sceneWindow: window)
                .Select(source => source.Uri.LocalPath), Is.EquivalentTo(expected));
        }
        // The broad proxy scan still includes all authored sources when there is no render window.
        Assert.That(ProxySourceEnumerator.EnumerateVideoSources(element).Select(source => source.Uri.LocalPath),
            Is.EquivalentTo(paths.Values));
    }

    // A SceneSound with the identity audio map (OffsetPosition 0, Speed 100, unanimated) samples the
    // referenced scene in element-local time, so a referenced-scene child outside the window is dropped;
    // a non-identity map (animated Speed) falls back to the full walk and keeps it.
    [Test]
    public void CollectRenderableSources_IdentitySceneSound_WindowsReferencedAudio()
    {
        string missingLate = Path.Combine(_root, "late.mp3");

        Scene BuildRoot(bool animateSpeed)
        {
            var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, $"child-{Guid.NewGuid():N}.scene")) };
            Element lateChild = CreateSoundElement(_root, missingLate);
            lateChild.Start.Value = MediaTime.FromSeconds(30);
            lateChild.Length.Value = MediaTime.FromSeconds(5);
            childScene.Children.Add(lateChild);

            var sceneSound = new SceneSound();
            if (animateSpeed)
            {
                var speed = new KeyFrameAnimation<float>();
                speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100f } });
                speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = 200f } });
                sceneSound.Speed.SetKeyFrameAnimation(speed);
            }

            var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, $"root-{Guid.NewGuid():N}.scene")) };
            sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
            Element outer = ElementWith(_root, sceneSound);
            outer.Length.Value = MediaTime.FromSeconds(40);
            scene.Children.Add(outer);
            return scene;
        }

        // Export [0s, 5s]: identity map windows the referenced scene, so the 30s child never composes and
        // its missing file is dropped; the animated-Speed map is a real remap and conservatively keeps it.
        IReadOnlyList<string> identityMissing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(BuildRoot(animateSpeed: false), new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(5))));
        IReadOnlyList<string> remappedMissing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(BuildRoot(animateSpeed: true), new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(5))));

        Assert.Multiple(() =>
        {
            Assert.That(identityMissing, Is.Empty);
            Assert.That(remappedMissing, Does.Contain(missingLate));
        });
    }

    // A DrawablePresenter whose Target is supplied by a reference-expression renders the resolved target,
    // so a missing source inside it must be preflighted even though Target.Value is null.
    [Test]
    public void CollectRenderableSources_ExpressionSuppliedPresenterTarget_IsWalked()
    {
        string missingVideo = Path.Combine(_root, "presented.mov");

        var presented = VideoDrawable(missingVideo);
        var presenter = new DrawablePresenter();
        presenter.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Drawable>(presented.Id.Value);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, presented));
        scene.Children.Add(ElementWith(_root, presenter));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(missingVideo));
    }

    // One walk reaches the same target first via a window-preserving DrawablePresenter and
    // then via a time-remapping DrawableTimeController. The controller's rangeless full walk is a superset
    // of the windowed one, so an identity-only visited check that lets the presenter suppress the
    // controller would omit media reachable only at the remapped time. A [6s,10s] export windows out the
    // 5s keyframe on every windowed path (the target's own element and the presenter), leaving the
    // controller's full walk the only path that reaches the missing remapped source.
    [Test]
    public void CollectRenderableSources_TargetViaPresenterThenTimeController_KeepsRemappedMedia()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string remappedMissing = Path.Combine(_root, "remapped.mov");
        File.WriteAllBytes(existing, [1]);

        var target = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(remappedMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(existing) } });
        target.Source.SetKeyFrameAnimation(animation);

        // Both flow operators reference the same target instance (Target is a reference property, so
        // sharing is allowed) so one walk visits it twice via the shared visited set.
        var presenter = new DrawablePresenter();
        presenter.Target.Value = target;
        var controller = new DrawableTimeController();
        controller.Target.Value = target;
        // Presenter first: its windowed visit would suppress the controller under an identity-only check.
        var group = new DrawableGroup();
        group.Children.Add(presenter);
        group.Children.Add(controller);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element groupElement = ElementWith(_root, group);
        groupElement.Length.Value = MediaTime.FromSeconds(15);
        scene.Children.Add(groupElement);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4))));

        Assert.That(missing, Does.Contain(remappedMissing));
    }

    // When a presenter Target has both a Value and a reference-expression, the render evaluates
    // the expression, so preflight must walk the expression's target — not the (stale) Value.
    [Test]
    public void CollectRenderableSources_PresenterTargetExpression_TakesPrecedenceOverCurrentValue()
    {
        string currentVideo = Path.Combine(_root, "current.mov");
        string expressionVideo = Path.Combine(_root, "expression.mov");
        File.WriteAllBytes(currentVideo, [1]);

        // Value points at an existing file; the expression points at a missing one. The render
        // opens the expression target, so its missing file must be reported.
        var currentTarget = VideoDrawable(currentVideo);
        var expressionTarget = VideoDrawable(expressionVideo);
        var presenter = new DrawablePresenter();
        presenter.Target.Value = currentTarget;
        presenter.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Drawable>(expressionTarget.Id.Value);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, expressionTarget));
        scene.Children.Add(ElementWith(_root, presenter));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(expressionVideo));
    }

    // A cyclic reference-expression chain (a presenter Target whose expression resolves back to its own
    // Target property) must not overflow the stack while enumerating. On cycle re-entry the render's
    // IsEvaluating guard yields DefaultValue (null), never the Value, so a missing Value
    // file must not be reported — resolution must not fall back to it.
    [Test]
    public void CollectRenderableSources_CyclicTargetExpression_DoesNotReportCurrentValueFile()
    {
        string missingCurrent = Path.Combine(_root, "current.mov");

        var presenter = new DrawablePresenter();
        // Value holds a missing file; the expression self-cycles back to the Target property. The
        // render evaluates the expression to DefaultValue (null) on cycle, so the missing file never opens.
        presenter.Target.Value = VideoDrawable(missingCurrent);
        presenter.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Drawable>(presenter.Id.Value, "Target");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, presenter));
        // Without a root the self-reference is unresolvable and never reaches the cycle branch under test.
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);

        IReadOnlyList<string> missing = null!;
        Assert.DoesNotThrow(() =>
            missing = ExportSourceValidator.GetMissingPaths(
                ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene)));
        Assert.That(missing, Does.Not.Contain(missingCurrent));
    }

    // A reference-expression whose target id cannot be resolved evaluates to DefaultValue (null), so
    // IExpressionProperty.Evaluate never samples the stale Value while the expression is set. A presenter
    // Target with a broken reference and a Value holding a missing file must therefore not report
    // that file — the render opens nothing.
    [Test]
    public void CollectRenderableSources_UnresolvablePresenterTargetExpression_DoesNotReportCurrentValueFile()
    {
        string missingCurrent = Path.Combine(_root, "current.mov");

        var presenter = new DrawablePresenter();
        presenter.Target.Value = VideoDrawable(missingCurrent);
        presenter.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Drawable>(Guid.NewGuid());

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, presenter));
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Not.Contain(missingCurrent));
    }

    // DrawableTimeController.PostReconcile renders context.Get(Target); with a broken reference the effective
    // target is DefaultValue (null), so the stale Value target's missing file must not be reported.
    [Test]
    public void CollectRenderableSources_UnresolvableTimeControllerTargetExpression_DoesNotReportCurrentValueFile()
    {
        string missingCurrent = Path.Combine(_root, "current.mov");

        var controller = new DrawableTimeController();
        controller.Target.Value = VideoDrawable(missingCurrent);
        controller.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Drawable>(Guid.NewGuid());

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, controller));
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Not.Contain(missingCurrent));
    }

    // FilterEffectPresenter and DelayAnimationEffect render their generated resource target from the
    // effective property value; a broken reference evaluates to DefaultValue, so a missing media source
    // inside the stale Value filter must not be reported.
    [Test]
    public void CollectRenderableSources_UnresolvableFilterTargetExpression_DoesNotReportCurrentValueFile()
    {
        string presenterMissing = Path.Combine(_root, "presenter-fx.mov");
        string delayMissing = Path.Combine(_root, "delay-fx.mov");

        var presenter = new Beutl.Graphics.Effects.FilterEffectPresenter();
        presenter.Target.Value = FilterWithMissingSource(presenterMissing);
        presenter.Target.Expression = Beutl.Engine.Expressions.Expression.CreateReference<FilterEffect>(Guid.NewGuid());

        var delay = new Beutl.Graphics.Effects.DelayAnimationEffect();
        delay.Effect.Value = FilterWithMissingSource(delayMissing);
        delay.Effect.Expression = Beutl.Engine.Expressions.Expression.CreateReference<FilterEffect>(Guid.NewGuid());

        var drawable = new SourceVideo();
        var group = (FilterEffectGroup)drawable.FilterEffect.Value!;
        group.Children.Add(presenter);
        group.Children.Add(delay);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, drawable));
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Not.Contain(presenterMissing).And.Not.Contain(delayMissing));
    }

    // SceneDrawable/SceneSound composite the effective ReferencedScene value; a broken reference evaluates
    // to DefaultValue, so missing media inside the stale Value scene must not be reported.
    [Test]
    public void CollectRenderableSources_UnresolvableReferencedSceneExpression_DoesNotReportCurrentValueMedia()
    {
        string missingImage = Path.Combine(_root, "child.png");
        string missingSound = Path.Combine(_root, "child.mp3");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneDrawable = new SceneDrawable();
        sceneDrawable.ReferencedScene.Value = childScene;
        sceneDrawable.ReferencedScene.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Scene>(Guid.NewGuid());

        var sceneSound = new SceneSound();
        sceneSound.ReferencedScene.Value = childScene;
        sceneSound.ReferencedScene.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Scene>(Guid.NewGuid());

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        scene.Children.Add(ElementWith(_root, sceneDrawable));
        scene.Children.Add(ElementWith(_root, sceneSound));
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Not.Contain(missingImage).And.Not.Contain(missingSound));
    }

    private static Beutl.Graphics.Effects.FilterEffect FilterWithMissingSource(string missingPath)
    {
        var node = new Beutl.NodeGraph.Nodes.VideoSourceNode();
        node.Source.Property!.SetValue(MakeVideoSource(missingPath));
        var graphEffect = new Beutl.NodeGraph.NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);
        return graphEffect;
    }

    // A save-frame preflight passes a zero-duration window; the referenced-scene child gate must
    // point-sample (Contains) like SortLayers, or a child active at the sampled time is wrongly skipped
    // and its missing media escapes preflight.
    [Test]
    public void CollectRenderableSources_SaveFrame_ReferencedSceneChildAtSampleTime_IsReported()
    {
        string missingImage = Path.Combine(_root, "child.png");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        Element child = CreateImageElement(_root, missingImage);
        child.Start.Value = MediaTime.Zero;
        child.Length.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(child);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        Element outer = ElementWith(_root, sceneDrawable);
        outer.Start.Value = MediaTime.Zero;
        outer.Length.Value = MediaTime.FromSeconds(10);
        scene.Children.Add(outer);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1)));

        Assert.That(missing, Does.Contain(missingImage));
    }

    // An AudioVisualizerDrawable.Source that is a SceneSound composes the referenced scene's audio to draw
    // its waveform; the structural SceneSound audio walk never fires for a property value, so preflight
    // must dispatch it or the referenced scene's missing audio is missed.
    [Test]
    public void CollectRenderableSources_VisualizerSceneSoundSource_ReportsReferencedAudio()
    {
        string missingSound = Path.Combine(_root, "vis.mp3");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneSound = new SceneSound();
        var visualizer = new Beutl.Graphics.AudioVisualizers.AudioWaveformDrawable();
        visualizer.Source.Value = sceneSound;

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, visualizer));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(missingSound));
    }

    // The property-held SceneSound composes the referenced scene from its own window start too, so a
    // sound clip before it must not be preflighted.
    [Test]
    public void CollectRenderableSources_VisualizerSceneSoundSourceWithStart_ExcludesPreWindowClips()
    {
        string beforeWindow = Path.Combine(_root, "before.mp3");
        string insideWindow = Path.Combine(_root, "inside.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
        };
        childScene.Children.Add(CreateSoundElement(_root, beforeWindow));
        Element inside = CreateSoundElement(_root, insideWindow);
        inside.Start.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(inside);

        var sceneSound = new SceneSound();
        var visualizer = new Beutl.Graphics.AudioVisualizers.AudioWaveformDrawable();
        visualizer.Source.Value = sceneSound;

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, visualizer, length: MediaTime.FromSeconds(10)));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { insideWindow }));
    }

    // A DrawableBrush paints a shape with a nested Drawable that BrushConstructor renders; it is reachable
    // only as a property value, so preflight must dispatch it or a missing source inside it is missed.
    [Test]
    public void CollectRenderableSources_DrawableBrushDrawable_ReportsNestedSource()
    {
        string missingVideo = Path.Combine(_root, "brush.mov");

        var brush = new DrawableBrush();
        brush.Drawable.Value = VideoDrawable(missingVideo);
        var shape = new RectShape();
        shape.Fill.Value = brush;

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        scene.Children.Add(ElementWith(_root, shape));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(missingVideo));
    }

    // A GeometryShapeNode.Fill node input set to a DrawableBrush is rendered through BrushConstructor, so
    // the node-input walk must thread the walk context and dispatch the nested Drawable.
    [Test]
    public void CollectRenderableSources_NodeInputDrawableBrush_ReportsNestedSource()
    {
        string missingVideo = Path.Combine(_root, "node-brush.mov");

        var brush = new DrawableBrush();
        brush.Drawable.Value = VideoDrawable(missingVideo);
        var node = new Beutl.NodeGraph.Nodes.GeometryShapeNode();
        node.Fill.Property!.SetValue(brush);
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        scene.Children.Add(ElementWith(_root, drawable));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(missingVideo));
    }

    // A disabled drawable never renders, so export preflight (skipDisabledElements) must not demand its
    // file even when it is reached through a node input — the node walk must honour that gate, not hard-
    // code it off.
    [Test]
    public void CollectRenderableSources_DisabledDrawableInNodeInput_IsNotReported()
    {
        string missingVideo = Path.Combine(_root, "disabled-node-brush.mov");

        SourceVideo disabledInner = VideoDrawable(missingVideo);
        disabledInner.IsEnabled.Value = false;
        var brush = new DrawableBrush();
        brush.Drawable.Value = disabledInner;
        var node = new Beutl.NodeGraph.Nodes.GeometryShapeNode();
        node.Fill.Property!.SetValue(brush);
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        scene.Children.Add(ElementWith(_root, drawable));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Not.Contain(missingVideo));
    }

    // A reference-expression whose target property value is a DrawableBrush resolves at render, so the
    // expression walk must thread the walk context and dispatch the nested Drawable. The holder is reachable
    // by id but not walked as a scene element, so the only path to its media is the expression.
    [Test]
    public void CollectRenderableSources_ExpressionResolvedDrawableBrush_ReportsNestedSource()
    {
        string missingVideo = Path.Combine(_root, "expr-brush.mov");

        var holderBrush = new DrawableBrush();
        holderBrush.Drawable.Value = VideoDrawable(missingVideo);
        var holder = new RectShape();
        holder.Fill.Value = holderBrush;

        var refShape = new RectShape();
        refShape.Fill.Expression = Beutl.Engine.Expressions.Expression.CreateReference<Brush>(holder.Id.Value, "Fill");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        scene.Children.Add(ElementWith(_root, refShape));
        var hierarchyRoot = new TestHierarchicalRoot();
        hierarchyRoot.HierarchicalChildren.Add(scene);
        hierarchyRoot.HierarchicalChildren.Add(holder);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Does.Contain(missingVideo));
    }

    // A video-muted layer contributes no picture (SceneCompositor.SortLayers skips it for the graphics
    // pass), so a missing video original on that layer must not block export or a save frame.
    [Test]
    public void CollectRenderableSources_VideoMutedLayer_SkipsVideoSource()
    {
        string missingVideo = Path.Combine(_root, "muted.mov");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element element = CreateVideoElement(_root, missingVideo);
        element.ZIndex.Value = 3;
        scene.Children.Add(element);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 3 }, IsVideoMuted = { Value = true } });

        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));
        IReadOnlyList<string> frame = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.Zero));

        Assert.Multiple(() =>
        {
            Assert.That(export, Is.Empty);
            Assert.That(frame, Is.Empty);
        });
    }

    // Mute is per-pass: a video-muted layer still plays its sound, so its audio original is still opened by
    // the audio pass and must remain a preflight blocker even though its picture is skipped.
    [Test]
    public void CollectRenderableSources_VideoMutedLayer_StillChecksAudioSource()
    {
        string missingSound = Path.Combine(_root, "muted-video.mp3");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element element = CreateSoundElement(_root, missingSound);
        element.ZIndex.Value = 2;
        scene.Children.Add(element);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } });

        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(export, Is.EqualTo(new[] { missingSound }));
    }

    // An audio-muted layer contributes no sound, so a missing audio original on it must not block export.
    [Test]
    public void CollectRenderableSources_AudioMutedLayer_SkipsAudioSource()
    {
        string missingSound = Path.Combine(_root, "muted.mp3");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element element = CreateSoundElement(_root, missingSound);
        element.ZIndex.Value = 1;
        scene.Children.Add(element);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsAudioMuted = { Value = true } });

        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(export, Is.Empty);
    }

    // With any solo layer active only solo layers render, so a missing original on a non-solo layer must
    // not block export while the soloed layer's missing original still does.
    [Test]
    public void CollectRenderableSources_SoloLayer_SkipsNonSoloElements()
    {
        string soloMissing = Path.Combine(_root, "solo.mov");
        string otherMissing = Path.Combine(_root, "other.mov");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element soloed = CreateVideoElement(_root, soloMissing);
        soloed.ZIndex.Value = 0;
        Element other = CreateVideoElement(_root, otherMissing);
        other.ZIndex.Value = 1;
        scene.Children.Add(soloed);
        scene.Children.Add(other);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 } });

        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(export, Is.EqualTo(new[] { soloMissing }));
    }

    // A referenced scene composes through its OWN SceneCompositor.SortLayers, so a muted / non-solo layer
    // inside an embedded scene is skipped at render time — a missing file on such a nested layer must not
    // block export either, mirroring the root-scene behavior.
    [Test]
    public void CollectRenderableSources_VideoMutedLayerInReferencedScene_SkipsVideoSource()
    {
        string missingImage = Path.Combine(_root, "muted-nested.png");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        Element child = CreateImageElement(_root, missingImage);
        child.ZIndex.Value = 4;
        childScene.Children.Add(child);
        childScene.Layers.Add(new TimelineLayer { ZIndex = { Value = 4 }, IsVideoMuted = { Value = true } });

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.Empty);
    }

    // A solo layer inside a referenced scene means only that scene's solo layers render; a missing file on
    // a non-solo nested layer must not block export while the soloed nested layer's missing file still does.
    [Test]
    public void CollectRenderableSources_SoloLayerInReferencedScene_SkipsNonSoloNestedElements()
    {
        string soloMissing = Path.Combine(_root, "nested-solo.png");
        string otherMissing = Path.Combine(_root, "nested-other.png");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        Element soloed = CreateImageElement(_root, soloMissing);
        soloed.ZIndex.Value = 0;
        Element other = CreateImageElement(_root, otherMissing);
        other.ZIndex.Value = 1;
        childScene.Children.Add(soloed);
        childScene.Children.Add(other);
        childScene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        childScene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 } });

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { soloMissing }));
    }

    // The audio-target branch of the nested-scene skip: a SceneSound composes the referenced scene's
    // audio through its SortLayers, so an audio-muted layer inside that scene contributes no sound and its
    // missing audio original must not block export.
    [Test]
    public void CollectRenderableSources_AudioMutedLayerInReferencedScene_SkipsAudioSource()
    {
        string missingSound = Path.Combine(_root, "muted-nested.mp3");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        Element child = CreateSoundElement(_root, missingSound);
        child.ZIndex.Value = 5;
        childScene.Children.Add(child);
        childScene.Layers.Add(new TimelineLayer { ZIndex = { Value = 5 }, IsAudioMuted = { Value = true } });

        // A default SceneSound has the identity audio map, so it windows the referenced scene per-target.
        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneSound));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.Empty);
    }

    // A frame reads what a placement gives to an input in place of the scene's own value, so only placements without one need the
    // file of the scene.
    [Test]
    public void CollectRenderableSources_PlacementValueReplacesTheMediaOfTheScene()
    {
        string sceneFile = Path.Combine(_root, "scene.mov"), placedFile = Path.Combine(_root, "placed.mov");
        (Scene inner, SceneInput input) = SceneWithVideoInput(VideoDrawable(sceneFile));
        var root = new Scene();
        SceneDrawable first = PlaceScene(root, inner, MediaTime.Zero, InputValue(input, VideoDrawable(placedFile)));
        SceneDrawable second = PlaceScene(root, inner, MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(Sources(root, 0, 4), Is.EqualTo(new[] { placedFile }));
            Assert.That(Sources(root, 5, 4), Is.EqualTo(new[] { sceneFile }));
            Assert.That(Sources(root, 0, 9), Is.EquivalentTo(new[] { sceneFile, placedFile }));
            // What is packed with the project or gets a proxy is still both.
            Assert.That(ProxySourceEnumerator.EnumerateFileSources(root.FindHierarchicalParent<Project>()!), Is.SupersetOf(new[] { sceneFile, placedFile }));
            Assert.That(ProxySourceEnumerator.EnumerateVideoSources((Element)((IHierarchical)first).HierarchicalParent!)
                .Select(source => source.Uri.LocalPath).Distinct(), Is.EquivalentTo(new[] { sceneFile, placedFile }));
        });

        second.InputValues.Add(InputValue(input, VideoDrawable(placedFile)));
        Assert.That(Sources(root, 0, 9), Is.EqualTo(new[] { placedFile }));
    }

    // An audio visualizer draws the sound that it holds as the scene plays it.
    [TestCase(false)]
    [TestCase(true)]
    public void CollectRenderableSources_PlacedSoundValueReplacesTheMediaOfTheScene(bool inVisualizer)
    {
        string sceneFile = Path.Combine(_root, "scene.wav"), placedFile = Path.Combine(_root, "placed.wav");
        var inner = new Scene();
        SourceSound holder = SoundDrawable(sceneFile);
        var input = new SceneInput { Holder = { Value = holder } };
        input.PropertyNames.Add(nameof(SourceSound.Source));
        inner.Inputs.Add(input);
        var follower = new SourceSound { Source = { Expression = new ReferenceExpression<SoundSource?>(holder.Id.Value, nameof(SourceSound.Source)) } };
        inner.Children.Add(ElementWith(_root, follower, length: MediaTime.FromSeconds(20)));
        var root = new Scene();
        var sound = new SceneSound();
        EngineObject content = inVisualizer
            ? new Beutl.Graphics.AudioVisualizers.AudioWaveformDrawable { Source = { Value = sound } }
            : sound;
        root.Children.Add(ElementWith(_root, content, MediaTime.Zero, MediaTime.FromSeconds(4)));
        sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, inner);
        Assert.That(HeardSources(), Is.EqualTo(new[] { sceneFile }));

        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = SoundDrawable(placedFile) } };
        value.PropertyNames.Add(nameof(SourceSound.Source));
        sound.InputValues.Add(value);
        Assert.That(HeardSources(), Is.EqualTo(new[] { placedFile }));
        // What is packed with the project is still both.
        Assert.That(ProxySourceEnumerator.EnumerateFileSources(root.FindHierarchicalParent<Project>()!), Is.SupersetOf(new[] { sceneFile, placedFile }));

        string[] HeardSources()
            => [.. ExportSourceValidator.CollectRenderableSources(root, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4)), inVisualizer, !inVisualizer)];
    }

    // No panel makes such a value, but a file can hold one.
    [Test]
    public void CollectRenderableSources_PlacedSoundValueThatRefersToTheSound_Ends()
    {
        string sceneFile = Path.Combine(_root, "scene.wav");
        var inner = new Scene();
        inner.Children.Add(CreateSoundElement(_root, sceneFile));
        var input = new SceneInput { Holder = { Value = new Beutl.Graphics.AudioVisualizers.AudioWaveformDrawable() } };
        input.PropertyNames.Add("Source");
        inner.Inputs.Add(input);
        var root = new Scene();
        var sound = new SceneSound();
        root.Children.Add(ElementWith(_root, sound));
        sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, inner);
        var holder = new Beutl.Graphics.AudioVisualizers.AudioWaveformDrawable();
        holder.Source.Expression = new ReferenceExpression<Sound?>(sound.Id.Value);
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add("Source");
        sound.InputValues.Add(value);

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, s_wholeScene), Is.EqualTo(new[] { sceneFile }));
    }

    // The keyframes of a placement's value count from the start of its element, whatever part of the scene it shows.
    [TestCase(false)]
    [TestCase(true)]
    public void CollectRenderableSources_PlacementValueKeyFrames_FollowTheElement(bool hidesOffset)
    {
        string early = Path.Combine(_root, "early.mov"), late = Path.Combine(_root, "late.mov"), sceneFile = Path.Combine(_root, "scene.mov");
        (Scene inner, SceneInput input) = SceneWithVideoInput(VideoDrawable(sceneFile));
        inner.Start.Value = MediaTime.FromSeconds(3);
        var holder = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        foreach ((double time, string path) in new[] { (1d, early), (3d, late) })
            animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = MakeVideoSource(path) } });
        ((IProperty)holder.Source).SetPropertyAnimation(animation);
        var root = new Scene();
        SceneDrawable placement = PlaceScene(root, inner, MediaTime.FromSeconds(10), InputValue(input, holder));
        placement.OffsetPosition.Value = MediaTime.FromSeconds(1);
        if (hidesOffset) placement.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(1)");

        // Without a known offset every keyframe counts, but still not the file of the scene.
        Assert.Multiple(() =>
        {
            Assert.That(Sources(root, 10, 1), Is.EquivalentTo(hidesOffset ? [early, late] : new[] { early }));
            Assert.That(Sources(root, 12, 1), Is.EquivalentTo(hidesOffset ? [early, late] : new[] { late }));
        });
    }

    // A placement in a placed scene can pass on what the outer placement gives.
    [Test]
    public void CollectRenderableSources_PlacementValueThatFollowsAnInput_TakesTheOuterPlacement()
    {
        string innerFile = Path.Combine(_root, "inner.mov"), middleFile = Path.Combine(_root, "middle.mov"), outerFile = Path.Combine(_root, "outer.mov");
        (Scene inner, SceneInput innerInput) = SceneWithVideoInput(VideoDrawable(innerFile));
        var middle = new Scene();
        SourceVideo middleHolder = VideoDrawable(middleFile);
        SceneInput middleInput = AddVideoInput(middle, middleHolder);
        var passedOn = new SourceVideo { Source = { Expression = new ReferenceExpression<VideoSource?>(middleHolder.Id.Value, nameof(SourceVideo.Source)) } };
        PlaceScene(middle, inner, MediaTime.Zero, InputValue(innerInput, passedOn));
        var root = new Scene();
        SceneDrawable placement = PlaceScene(root, middle, MediaTime.Zero);
        Assert.That(Sources(root, 0, 4), Is.EqualTo(new[] { middleFile }));

        placement.InputValues.Add(InputValue(middleInput, VideoDrawable(outerFile)));
        Assert.That(Sources(root, 0, 4), Is.EqualTo(new[] { outerFile }));
    }

    private static string[] Sources(Scene scene, double start, double duration)
        => [.. ExportSourceValidator.CollectRenderableSources(
            scene, new TimeRange(MediaTime.FromSeconds(start), MediaTime.FromSeconds(duration)), true, false)];

    // A scene whose only element shows the video of its input.
    private (Scene Scene, SceneInput Input) SceneWithVideoInput(SourceVideo holder)
    {
        var scene = new Scene();
        SceneInput input = AddVideoInput(scene, holder);
        var follower = new SourceVideo { Source = { Expression = new ReferenceExpression<VideoSource?>(holder.Id.Value, nameof(SourceVideo.Source)) } };
        scene.Children.Add(ElementWith(_root, follower, length: MediaTime.FromSeconds(20)));
        return (scene, input);
    }

    private static SceneInput AddVideoInput(Scene scene, SourceVideo holder)
    {
        var input = new SceneInput { Holder = { Value = holder } };
        input.PropertyNames.Add(nameof(SourceVideo.Source));
        scene.Inputs.Add(input);
        return input;
    }

    private static SceneInputValue InputValue(SceneInput input, SourceVideo holder)
    {
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(SourceVideo.Source));
        return value;
    }

    private SceneDrawable PlaceScene(Scene outer, Scene inner, MediaTime start, params SceneInputValue[] values)
    {
        var placement = new SceneDrawable();
        outer.Children.Add(ElementWith(_root, placement, start, MediaTime.FromSeconds(4)));
        placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, inner);
        foreach (SceneInputValue value in values)
            placement.InputValues.Add(value);
        return placement;
    }

    [Test]
    public async Task CheckSourcesAsync_RemembersOpenedFilesUntilTheFileOrDecodersChange()
    {
        string file = Path.Combine(_root, "remember.wav");
        File.WriteAllBytes(file, [1, 2, 3]);
        var decoder = new CountingDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] audio = [new(file, MediaMode.Audio)];

        Assert.That((await ExportSourceValidator.CheckSourcesAsync(audio, decoders, CancellationToken.None)).Unopenable,
            Is.Empty);
        int opens = decoder.OpenCount;
        Assert.That(opens, Is.GreaterThan(0));

        Assert.That((await ExportSourceValidator.CheckSourcesAsync(audio, decoders, CancellationToken.None)).Unopenable,
            Is.Empty);
        Assert.That(decoder.OpenCount, Is.EqualTo(opens), "An unchanged file is not opened again.");

        File.WriteAllBytes(file, [1, 2, 3, 4]);
        await ExportSourceValidator.CheckSourcesAsync(audio, decoders, CancellationToken.None);
        int sizeChanged = decoder.OpenCount;
        Assert.That(sizeChanged, Is.GreaterThan(opens), "A new size opens the file again.");
        opens = sizeChanged;

        DateTime changed = File.GetLastWriteTimeUtc(file).AddSeconds(10);
        File.SetLastWriteTimeUtc(file, changed);
        await ExportSourceValidator.CheckSourcesAsync(audio, decoders, CancellationToken.None);
        int dateChanged = decoder.OpenCount;
        Assert.That(dateChanged, Is.GreaterThan(opens), "A new date opens the file again.");
        opens = dateChanged;

        ExportSourceValidator.ExportSourceFile[] video = [new(file, MediaMode.Video)];
        await ExportSourceValidator.CheckSourcesAsync(video, decoders, CancellationToken.None);
        int streamsChanged = decoder.OpenCount;
        Assert.That(streamsChanged, Is.GreaterThan(opens), "Another requested stream opens the file again.");
        opens = streamsChanged;

        decoders.Register(new OtherDecoder());
        await ExportSourceValidator.CheckSourcesAsync(video, decoders, CancellationToken.None);
        int decodersChanged = decoder.OpenCount;
        Assert.That(decodersChanged, Is.GreaterThan(opens), "A change of the decoders opens the file again.");
        opens = decodersChanged;

        var otherDecoders = new DecoderRegistry(new());
        otherDecoders.Register(decoder);
        await ExportSourceValidator.CheckSourcesAsync(video, otherDecoders, CancellationToken.None);
        Assert.That(decoder.OpenCount, Is.GreaterThan(opens), "Another registry does not use what this one remembered.");
    }

    [Test]
    public async Task CheckSourcesAsync_AsksAgainAboutAFailure()
    {
        string file = Path.Combine(_root, "failure.wav");
        File.WriteAllBytes(file, [1, 2, 3]);
        var decoder = new CountingDecoder { Refuse = true };
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = [new(file, MediaMode.Audio)];

        ExportSourceValidator.ExportSourceCheck first =
            await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Assert.That(first.Unopenable, Is.EqualTo(new[] { file }));
        int opens = decoder.OpenCount;

        ExportSourceValidator.ExportSourceCheck second =
            await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Assert.That(second.Unopenable, Is.EqualTo(new[] { file }));
        Assert.That(decoder.OpenCount, Is.GreaterThan(opens), "A failure is asked again.");

        decoder.Refuse = false;
        ExportSourceValidator.ExportSourceCheck opened =
            await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Assert.That(opened.Unopenable, Is.Empty);
        int openedCalls = decoder.OpenCount;
        await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Assert.That(decoder.OpenCount, Is.EqualTo(openedCalls));
    }

    [TestCase(MediaMode.Audio, AnswerKind.Opens)]
    [TestCase(MediaMode.Audio, AnswerKind.Refuses)]
    [TestCase(MediaMode.Audio, AnswerKind.NoSound)]
    [TestCase(MediaMode.Video, AnswerKind.Opens)]
    [TestCase(MediaMode.Video, AnswerKind.Refuses)]
    [TestCase(MediaMode.Video, AnswerKind.NoSound)]
    [TestCase(MediaMode.AudioVideo, AnswerKind.Opens)]
    [TestCase(MediaMode.AudioVideo, AnswerKind.Refuses)]
    [TestCase(MediaMode.AudioVideo, AnswerKind.NoSound)]
    public async Task CheckSourcesAsync_StopsOpeningAfterCancellationAndKeepsWhatItFound(MediaMode streams, AnswerKind answer)
    {
        string root = Path.Combine(_root, "cancel");
        Directory.CreateDirectory(root);
        ExportSourceValidator.ExportSourceFile[] sources =
        [
            .. Enumerable.Range(0, 6).Select(i =>
            {
                string path = Path.Combine(root, $"{i}.group");
                File.WriteAllText(path, "good");
                return new ExportSourceValidator.ExportSourceFile(path, streams);
            }),
        ];
        var decoder = new CancelGroupDecoder(answer);
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        using var cancellation = new CancellationTokenSource();
        string state = $"{streams}/{answer}";

        Task<ExportSourceValidator.ExportSourceCheck> check =
            ExportSourceValidator.CheckSourcesAsync(sources, decoders, cancellation.Token);
        try
        {
            await decoder.FourStarted.Task.WaitAsync(TestLimits.Hang);
            Assert.That(decoder.OpenCount, Is.EqualTo(4), $"{state}: four openings started before cancelling.");
            cancellation.Cancel();
        }
        finally
        {
            decoder.Release();
        }

        try
        {
            await check.WaitAsync(TestLimits.Hang);
            Assert.Fail($"{state}: the replaced check was not cancelled.");
        }
        catch (OperationCanceledException)
        {
        }
        // The caller stopped waiting at once. The count is final only when the work has ended.
        await WaitForChecksToEndAsync();
        Assert.That(decoder.OpenCount, Is.EqualTo(4), $"{state}: an opening started after the check was cancelled.");

        ExportSourceValidator.ExportSourceCheck second =
            await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None).WaitAsync(TestLimits.Hang);
        if (answer == AnswerKind.Refuses)
        {
            Assert.That(second.Unopenable, Is.EqualTo(sources.Select(source => source.Path).Order(StringComparer.Ordinal)),
                $"{state}: a refused file is refused again.");
            return;
        }

        Assert.That(second.Unopenable, Is.Empty, state);
        if (answer == AnswerKind.Opens)
        {
            Assert.That(decoder.OpenCount, Is.EqualTo(streams == MediaMode.AudioVideo ? 12 : 6),
                $"{state}: the four openings before cancelling were remembered.");
        }

        int afterSecond = decoder.OpenCount;
        ExportSourceValidator.ExportSourceCheck third =
            await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None).WaitAsync(TestLimits.Hang);
        Assert.That(third.Unopenable, Is.Empty, state);
        Assert.That(decoder.OpenCount, Is.EqualTo(afterSecond), $"{state}: what opened is remembered.");
    }

    // The panel keeps the export off while a check has a file to open, and only then.
    [Test]
    public async Task HasFilesToOpenAsync_IsFalseOnlyForFilesThatHaveBeenFoundOpenable(
        [Values(MediaMode.Audio, MediaMode.Video, MediaMode.AudioVideo)] MediaMode streams, [Values] AnswerKind answer)
    {
        string file = Path.Combine(_root, "one.group");
        string image = Path.Combine(_root, "image.group");
        File.WriteAllText(file, "good");
        File.WriteAllText(image, "good");
        var decoder = new CancelGroupDecoder(answer);
        decoder.Release();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources =
            [new(image, null), new(Path.Combine(_root, "gone.group"), streams), new(file, streams)];
        Task<bool> HasFilesToOpen() => ExportSourceValidator.HasFilesToOpenAsync(sources, decoders, CancellationToken.None);
        string state = $"{streams}/{answer}";

        Assert.That(await HasFilesToOpen(), Is.True, $"{state}: before the check.");
        await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Assert.That(await HasFilesToOpen(), Is.EqualTo(answer == AnswerKind.Refuses), $"{state}: after the check.");
        File.WriteAllText(file, "changed");
        Assert.That(await HasFilesToOpen(), Is.True, $"{state}: after the file has changed.");
    }

    // The check of one file ends only when its openings have ended, so all that it opens is counted by then.
    [Test]
    public async Task IsOpenableForExportAsync_OpensNothingMoreAfterCancellationDuringAnOpening(
        [Values(MediaMode.Audio, MediaMode.Video, MediaMode.AudioVideo)] MediaMode streams, [Values] AnswerKind answer)
    {
        string file = Path.Combine(_root, "one.group");
        File.WriteAllText(file, "good");
        var decoder = new CancelGroupDecoder(answer);
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        using var cancellation = new CancellationTokenSource();

        Task<bool> check = Task.Run(() => MediaCheck.IsOpenableForExportAsync(decoders, file, streams, cancellation.Token).AsTask());
        try
        {
            Assert.That(await TestLimits.UntilAsync(() => decoder.OpenCount == 1), Is.True, "The file was not opened.");
            cancellation.Cancel();
        }
        finally
        {
            decoder.Release();
        }

        await WaitForEndAsync(check);
        Assert.That(decoder.OpenCount, Is.EqualTo(1), $"{streams}/{answer}: an opening started after the check was cancelled.");
    }

    [Test]
    public async Task IsOpenableForExportAsync_OpensNothingAfterCancellationWhileWaitingForAPlace(
        [Values(MediaMode.Audio, MediaMode.Video, MediaMode.AudioVideo)] MediaMode streams, [Values] AnswerKind answer)
    {
        var holding = new LimitDecoder();
        var holders = new DecoderRegistry(new());
        holders.Register(holding);
        var decoder = new CancelGroupDecoder(answer);
        decoder.Release();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        string file = Path.Combine(_root, "one.group");
        File.WriteAllText(file, "good");
        using var cancellation = new CancellationTokenSource();
        Task<bool>[] held =
        [
            .. CreateLimitSources(MediaCheck.MaxDecoders).Select(source => Task.Run(() =>
                MediaCheck.IsOpenableForExportAsync(holders, source.Path, MediaMode.Audio, CancellationToken.None).AsTask())),
        ];
        try
        {
            await holding.FourStarted.Task.WaitAsync(TestLimits.Hang);
            Task<bool> check = Task.Run(() => MediaCheck.IsOpenableForExportAsync(decoders, file, streams, cancellation.Token).AsTask());
            Assert.That(await TestLimits.UntilAsync(() => MediaCheck.WaitingForPlaceForTest > 0 || check.IsCompleted), Is.True,
                "The check did not wait for a place.");

            cancellation.Cancel();
            // It ends while all places are still held.
            await Assert.CatchAsync<OperationCanceledException>(() => check.WaitAsync(TestLimits.Hang));
        }
        finally
        {
            holding.Release();
            await Task.WhenAll(held).WaitAsync(TestLimits.Hang);
        }

        Assert.That(decoder.OpenCount, Is.Zero, $"{streams}/{answer}: the cancelled check opened its file.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CheckSourcesAsync_ConcurrentChecksRetryOnlyRefusals(bool passes)
    {
        var decoder = new LimitDecoder(passes);
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        string file = CreateLimitSources(1)[0].Path;
        Task<ExportSourceValidator.ExportSourceCheck> Check() =>
            ExportSourceValidator.CheckSourcesAsync([new(file, MediaMode.Video)], decoders, CancellationToken.None);

        Task<ExportSourceValidator.ExportSourceCheck> first = Check();
        Task<ExportSourceValidator.ExportSourceCheck> second;
        try
        {
            Assert.That(await TestLimits.UntilAsync(() => decoder.OpenCount == 1), Is.True);
            second = Check();
            Assert.That(await TestLimits.UntilAsync(() => MediaCheck.WaitingForOpeningForTest > 0 || decoder.OpenCount > 1), Is.True);
            Assert.That(decoder.OpenCount, Is.EqualTo(1));
        }
        finally
        {
            decoder.Release();
        }

        foreach (var result in await Task.WhenAll(first, second).WaitAsync(TestLimits.Hang))
            Assert.That(result.Unopenable.Count, Is.EqualTo(passes ? 0 : 1));
        Assert.That(decoder.OpenCount, Is.EqualTo(passes ? 1 : 2));
    }

    [Test]
    public async Task CheckSourcesAsync_ReplacingOneHangingFileLeavesRoomForNewFiles()
    {
        var decoder = new LimitDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        var files = CreateLimitSources(1);
        string path = Path.Combine(_root, "good.limit");
        File.WriteAllText(path, "good");
        try
        {
            for (int i = 0; i < 6; i++)
            {
                using var cancellation = new CancellationTokenSource();
                Task check = ExportSourceValidator.CheckSourcesAsync([files[0]], decoders, cancellation.Token);
                Assert.That(await TestLimits.UntilAsync(() => i == 0 ? decoder.OpenCount == 1
                    : MediaCheck.WaitingForOpeningForTest > 0 || decoder.OpenCount > 1), Is.True);
                cancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(() => check.WaitAsync(TestLimits.Hang));
                Assert.That(await TestLimits.UntilAsync(() => MediaCheck.WaitingForOpeningForTest == 0), Is.True);
                Assert.That(MediaCheck.FreePlacesForTest, Is.EqualTo(MediaCheck.MaxDecoders - 1));
                Assert.That(decoder.OpenCount, Is.EqualTo(1));
            }

            var good = await ExportSourceValidator.CheckSourcesAsync([new(path, MediaMode.Audio)], decoders, CancellationToken.None)
                .WaitAsync(TestLimits.Hang);
            Assert.That(good.Unopenable, Is.Empty);
            Assert.That(decoder.Peak, Is.EqualTo(2));
        }
        finally
        {
            decoder.Release();
        }

        await ExportSourceValidator.CheckSourcesAsync([files[0]], decoders, CancellationToken.None).WaitAsync(TestLimits.Hang);
        Assert.That(decoder.OpenCount, Is.EqualTo(2));
        Assert.That(MediaCheck.FreePlacesForTest, Is.EqualTo(MediaCheck.MaxDecoders));
    }

    [Test]
    public async Task CheckSourcesAsync_ReplacedCheckKeepsTheSharedLimitOfFourOpenings()
    {
        var decoder = new LimitDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = CreateLimitSources(6);
        using var cancellation = new CancellationTokenSource();

        Task<ExportSourceValidator.ExportSourceCheck> replaced =
            ExportSourceValidator.CheckSourcesAsync(sources, decoders, cancellation.Token);
        Task<ExportSourceValidator.ExportSourceCheck> next;
        try
        {
            await decoder.FourStarted.Task.WaitAsync(TestLimits.Hang);
            cancellation.Cancel();
            next = ExportSourceValidator.CheckSourcesAsync(sources.Reverse().ToArray(), decoders, CancellationToken.None);
            Assert.That(await TestLimits.UntilAsync(() =>
                MediaCheck.WaitingForPlaceForTest > 0 || decoder.Peak > MediaCheck.MaxDecoders || next.IsCompleted),
                Is.True, "The replaced check did not reach the shared limit.");
        }
        finally
        {
            decoder.Release();
        }
        try
        {
            await replaced.WaitAsync(TestLimits.Hang);
            Assert.Fail("The replaced check was not cancelled.");
        }
        catch (OperationCanceledException)
        {
        }
        ExportSourceValidator.ExportSourceCheck check = await next.WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(decoder.Peak, Is.LessThanOrEqualTo(MediaCheck.MaxDecoders), "More than four files were opened at once.");
            Assert.That(check.Unopenable, Is.Empty, "A good file was named as bad.");
        });
    }

    [Test]
    public async Task CheckSourcesAsync_TwoChecksTogetherShareTheLimitOfFourOpenings()
    {
        var decoder = new LimitDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = CreateLimitSources(6);

        Task<ExportSourceValidator.ExportSourceCheck> first =
            ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        Task<ExportSourceValidator.ExportSourceCheck> second;
        try
        {
            await decoder.FourStarted.Task.WaitAsync(TestLimits.Hang);
            second = ExportSourceValidator.CheckSourcesAsync(sources.Reverse().ToArray(), decoders, CancellationToken.None);
            Assert.That(await TestLimits.UntilAsync(() =>
                MediaCheck.WaitingForPlaceForTest > 0 || decoder.Peak > MediaCheck.MaxDecoders || second.IsCompleted),
                Is.True, "The second check did not reach the shared limit.");
        }
        finally
        {
            decoder.Release();
        }
        ExportSourceValidator.ExportSourceCheck[] results =
            await Task.WhenAll(first, second).WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(decoder.Peak, Is.LessThanOrEqualTo(MediaCheck.MaxDecoders), "More than four files were opened at once.");
            Assert.That(results.SelectMany(result => result.Unopenable), Is.Empty, "A good file was named as bad.");
        });
    }

    [Test]
    public async Task CheckSourcesAsync_CancellingWhileWaitingForAPlaceEndsTheCheckAtOnce()
    {
        var decoder = new LimitDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = CreateLimitSources(6);
        // Only the checks of this test are counted below.
        await WaitForChecksToEndAsync();
        Task<ExportSourceValidator.ExportSourceCheck> first =
            ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        try
        {
            await decoder.FourStarted.Task.WaitAsync(TestLimits.Hang);

            string waiting = Path.Combine(_root, "waiting.limit");
            File.WriteAllText(waiting, "good");
            using var cancellation = new CancellationTokenSource();
            Task<ExportSourceValidator.ExportSourceCheck> second = ExportSourceValidator.CheckSourcesAsync(
                [new(waiting, MediaMode.Audio)], decoders, cancellation.Token);
            Assert.That(await TestLimits.UntilAsync(() =>
                MediaCheck.WaitingForPlaceForTest > 0 || second.IsCompleted),
                Is.True, "The second check did not wait for a place.");

            cancellation.Cancel();
            try
            {
                await second.WaitAsync(TestLimits.Hang);
                Assert.Fail("A check waiting for a place was not cancelled.");
            }
            catch (OperationCanceledException)
            {
            }
            // Its work ends too, while all places are still held, and only the first check goes on.
            await WaitForChecksToEndAsync(stillRunning: 1);
            Assert.That(decoder.OpenCount, Is.EqualTo(4), "The cancelled check opened its file.");
            Assert.That(decoder.Peak, Is.LessThanOrEqualTo(MediaCheck.MaxDecoders));
        }
        finally
        {
            decoder.Release();
        }
        ExportSourceValidator.ExportSourceCheck result = await first.WaitAsync(TestLimits.Hang);
        Assert.That(result.Unopenable, Is.Empty);
        Assert.That(decoder.OpenCount, Is.EqualTo(sources.Length), "The cancelled check opened its file.");
    }

    [Test]
    public async Task CheckSourcesAsync_GivesThePlaceBackWhenAnOpeningThrows()
    {
        string broken = Path.Combine(_root, "throws.throw");
        File.WriteAllText(broken, "not media");
        var throwingDecoders = new DecoderRegistry(new());
        throwingDecoders.Register(new ThrowingDecoder());
        ExportSourceValidator.ExportSourceCheck bad = await ExportSourceValidator.CheckSourcesAsync(
            [new(broken, MediaMode.Audio)], throwingDecoders, CancellationToken.None).WaitAsync(TestLimits.Hang);
        Assert.That(bad.Unopenable, Is.EqualTo(new[] { broken }));

        var decoder = new LimitDecoder();
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = CreateLimitSources(6);
        Task<ExportSourceValidator.ExportSourceCheck> check =
            ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None);
        try
        {
            await decoder.FourStarted.Task.WaitAsync(TestLimits.Hang);
        }
        finally
        {
            decoder.Release();
        }
        ExportSourceValidator.ExportSourceCheck result = await check.WaitAsync(TestLimits.Hang);
        Assert.That(result.Unopenable, Is.Empty);
    }

    // Until the work has ended, whether it was cancelled or had all it needed before that.
    private static async Task WaitForEndAsync(Task work)
    {
        try
        {
            await work.WaitAsync(TestLimits.Hang);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The work of a check goes on after a cancelled caller has stopped waiting for it, and only its end says what it opened.
    private static async Task WaitForChecksToEndAsync(int stillRunning = 0)
        => Assert.That(await TestLimits.UntilAsync(() => ExportSourceValidator.RunningChecksForTest == stillRunning), Is.True,
            "The work of a check did not end.");

    private ExportSourceValidator.ExportSourceFile[] CreateLimitSources(int count)
    {
        string root = Path.Combine(_root, "limit");
        Directory.CreateDirectory(root);
        return
        [
            .. Enumerable.Range(0, count).Select(i =>
            {
                string path = Path.Combine(root, $"{i}.limit");
                File.WriteAllText(path, "good");
                return new ExportSourceValidator.ExportSourceFile(path, MediaMode.Audio);
            }),
        ];
    }

    [Test]
    public async Task CheckSourcesAsync_AllowsASoundWithoutAudioButNotAVideoWithoutVideoOrAFileNoDecoderOpens()
    {
        string silent = Path.Combine(_root, "silent.video");
        string soundOnly = Path.Combine(_root, "sound-only.audio");
        string broken = Path.Combine(_root, "broken.wav");
        File.WriteAllBytes(silent, [1, 2, 3]);
        File.WriteAllBytes(soundOnly, [1, 2, 3]);
        File.WriteAllBytes(broken, [1, 2, 3]);
        var decoders = new DecoderRegistry(new());
        decoders.Register(new ShapeDecoder());

        ExportSourceValidator.ExportSourceCheck check = await ExportSourceValidator.CheckSourcesAsync(
            [
                new(silent, MediaMode.Audio),
                new(soundOnly, MediaMode.Video),
                new(broken, MediaMode.Audio),
            ],
            decoders, CancellationToken.None);

        Assert.That(check.Missing, Is.Empty);
        Assert.That(check.Unopenable, Is.EqualTo(new[] { broken, soundOnly }.Order(StringComparer.Ordinal)));
        ExportSourceValidator.ExportSourceCheck videoOnly = await ExportSourceValidator.CheckSourcesAsync(
            [new(silent, MediaMode.Video)], decoders, CancellationToken.None);
        Assert.That(videoOnly.Unopenable, Is.Empty);
    }

    [Test]
    public async Task CheckSourcesAsync_MatchesWhatVideoAndSoundSourcesRead()
    {
        string root = Path.Combine(_root, "matrix");
        Directory.CreateDirectory(root);
        (bool Drops, bool ReportsEmptyAudio, bool Silent)[] kinds =
        [
            (true, false, false),
            (false, false, false),
            (true, true, false),
            (true, false, true),
        ];
        var sets = new List<IDecoderInfo[]>();
        foreach (var kind in kinds)
            sets.Add([new MatrixDecoder('a', kind.Drops, kind.ReportsEmptyAudio, kind.Silent)]);
        foreach (var first in kinds)
        {
            foreach (var second in kinds)
            {
                sets.Add([
                    new MatrixDecoder('a', first.Drops, first.ReportsEmptyAudio, first.Silent),
                    new MatrixDecoder('b', second.Drops, second.ReportsEmptyAudio, second.Silent),
                ]);
            }
        }
        int total = 0;
        try
        {
            foreach (IDecoderInfo[] set in sets)
            {
                foreach (char video in "-abx")
                {
                    foreach (char audio in "-abx")
                    {
                        foreach (string use in (string[])["V", "A", "VA"])
                        {
                            var decoders = new DecoderRegistry(new());
                            foreach (IDecoderInfo decoder in set) decoders.Register(decoder);
                            string file = Path.Combine(root, $"{total++}.matrix");
                            File.WriteAllText(file, $"{video}{audio}");
                            bool videoReads;
                            var videoSource = new VideoSource();
                            videoSource.ReadFrom(new Uri(file));
                            using VideoSource.Resource videoResource = videoSource.ToResource(
                                new CompositionContext(MediaTime.Zero) { Decoders = decoders, DisableResourceShare = true });
                            videoReads = !videoResource.IsOffline;

                            bool soundReads;
                            var soundSource = new SoundSource();
                            soundSource.ReadFrom(new Uri(file));
                            using SoundSource.Resource soundResource = soundSource.ToResource(
                                new CompositionContext(MediaTime.Zero) { Decoders = decoders, DisableResourceShare = true });
                            soundReads = soundResource.MediaReader is { HasAudio: true };

                            var scene = new Scene(64, 64, "matrix") { Duration = { Value = MediaTime.FromSeconds(1) } };
                            int z = 0;
                            if (use.Contains('V'))
                            {
                                Element element = ElementWith(root, VideoDrawable(file));
                                element.ZIndex.Value = z++;
                                scene.Children.Add(element);
                            }

                            if (use.Contains('A'))
                            {
                                Element element = ElementWith(root, SoundDrawable(file));
                                element.ZIndex.Value = z;
                                scene.Children.Add(element);
                            }
                            IReadOnlyList<ExportSourceValidator.ExportSourceFile> files = ExportSourceValidator.CollectFileSources(
                                scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), true, true);

                            ExportSourceValidator.ExportSourceCheck firstCheck =
                                await ExportSourceValidator.CheckSourcesAsync(files, decoders, CancellationToken.None);
                            bool refused = firstCheck.Unopenable.Count > 0;
                            bool hasVideo = video != '-';
                            bool hasAudio = audio != '-';
                            // Known gap: an extension can silently drop unsupported audio. If the picture opens
                            // and the reader reports no sound stream, it is indistinguishable from a silent video.
                            bool silentlyDroppedAudio = hasAudio && !soundReads && videoReads
                                && !set.OfType<MatrixDecoder>().Any(d => d.ReportsEmptyAudio)
                                && set.OfType<MatrixDecoder>().SingleOrDefault(d => d.Codec == video)?.Silent == true;
                            bool expectedRefused = (use.Contains('V') && !videoReads)
                                || (use.Contains('A') && !soundReads && !silentlyDroppedAudio && (hasAudio || !videoReads));
                            string state = $"decoders=[{string.Join(", ", set.Select(d => d.Name))}] file(video={video}, audio={audio}) use={use}"
                                + $" VideoSource reads={videoReads} SoundSource reads={soundReads} streams={files.Single().Streams}";
                            Assert.That(refused, Is.EqualTo(expectedRefused), state);

                            ExportSourceValidator.ExportSourceCheck secondCheck =
                                await ExportSourceValidator.CheckSourcesAsync(files, decoders, CancellationToken.None);
                            Assert.That(secondCheck.Unopenable, Is.EqualTo(firstCheck.Unopenable),
                                $"{state} second check");

                            foreach (MediaMode mode in (MediaMode[])[MediaMode.Video, MediaMode.Audio, MediaMode.AudioVideo])
                            {
                                bool canOpen = MediaCheck.CanOpen(decoders, file, mode);
                                bool freshOpens;
                                using (MediaReader? fresh = decoders.OpenMediaFile(file, new MediaOptions(mode)))
                                {
                                    freshOpens = fresh is not null
                                        && (!mode.HasFlag(MediaMode.Video) || fresh.HasVideo)
                                        && (!mode.HasFlag(MediaMode.Audio) || fresh.HasAudio);
                                }
                                Assert.That(canOpen, Is.EqualTo(freshOpens), $"{state} CanOpen({mode})");
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        Assert.That(total, Is.EqualTo(960));
    }

    [Test]
    [TestCase(MediaMode.Video)]
    [TestCase(MediaMode.AudioVideo)]
    public async Task CheckSourcesAsync_DoesNotRememberAFailureThatPassed(MediaMode streams)
    {
        string file = Path.Combine(_root, "momentary.moody");
        File.WriteAllBytes(file, [1, 2, 3]);
        var decoder = new MoodyDecoder { VideoFails = true };
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        ExportSourceValidator.ExportSourceFile[] sources = [new(file, streams)];

        Assert.That((await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None)).Unopenable,
            Is.EqualTo(new[] { file }));
        Assert.That(MediaCheck.CanOpen(decoders, file, streams), Is.False);

        decoder.VideoFails = false;
        Assert.That(decoders.OpenMediaFile(file, new MediaOptions(MediaMode.Video)) is { HasVideo: true }, Is.True);
        Assert.That((await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None)).Unopenable,
            Is.Empty);
        Assert.That(MediaCheck.CanOpen(decoders, file, streams), Is.True);
    }

    [Test]
    public async Task CheckSourcesAsync_FollowsTheTargetOfALinkWhenReadingItsStamp()
    {
        string root = Path.Combine(_root, "link");
        Directory.CreateDirectory(root);
        string target = Path.Combine(root, "target.link");
        string link = Path.Combine(root, "link.link");
        File.WriteAllText(target, "good");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore($"A symbolic link cannot be made here: {ex.Message}");
        }

        try
        {
            var decoders = new DecoderRegistry(new());
            decoders.Register(new ContentLinkDecoder());
            ExportSourceValidator.ExportSourceFile[] sources = [new(link, MediaMode.Audio)];

            Assert.That((await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None)).Unopenable,
                Is.Empty);

            File.WriteAllText(target, "bad, and longer than the good file was");
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(5));
            Assert.That((await ExportSourceValidator.CheckSourcesAsync(sources, decoders, CancellationToken.None)).Unopenable,
                Is.EqualTo(new[] { link }));
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
        }
    }

    private static SourceSound SoundDrawable(string sourcePath)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(sourcePath));
        var sound = new SourceSound();
        sound.Source.Value = source;
        return sound;
    }

    private static VideoSource MakeVideoSource(string sourcePath)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(sourcePath));
        return source;
    }

    private static SourceVideo VideoDrawable(string sourcePath)
    {
        var drawable = new SourceVideo();
        drawable.Source.Value = MakeVideoSource(sourcePath);
        return drawable;
    }

    private static Element CreateVideoElement(string root, string sourcePath)
        => ElementWith(root, VideoDrawable(sourcePath));

    private static Element CreateImageElement(string root, string sourcePath)
    {
        var source = new ImageSource();
        source.ReadFrom(new Uri(sourcePath));
        var drawable = new SourceImage();
        drawable.Source.Value = source;
        return ElementWith(root, drawable);
    }

    private static Element CreateSoundElement(string root, string sourcePath)
        => ElementWith(root, SoundDrawable(sourcePath));

    private static Element ElementWith(
        string root, Beutl.Engine.EngineObject obj, MediaTime? start = null, MediaTime? length = null)
    {
        var element = new Element
        {
            Start = { Value = start ?? MediaTime.Zero },
            Length = { Value = length ?? MediaTime.FromSeconds(1) },
            IsEnabled = { Value = true },
            Uri = new Uri(Path.Combine(root, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(obj);
        return element;
    }

    // codec: '-' no stream, 'a' decoder A knows it, 'b' decoder B knows it, 'x' nobody knows it
    private sealed class MatrixDecoder(char knows, bool drops, bool reportsEmptyAudio, bool silent) : IDecoderInfo
    {
        public char Codec => knows;

        public bool Silent => silent;

        public bool ReportsEmptyAudio => reportsEmptyAudio;

        public string Name => silent ? $"{knows}-silent" : $"{knows}{(drops ? (reportsEmptyAudio ? "-reports-empty" : "-drops") : "-refuses")}";

        public IEnumerable<string> VideoExtensions() => [".matrix"];

        public IEnumerable<string> AudioExtensions() => [".matrix"];

        public MediaReader? Open(string file, MediaOptions options)
        {
            string text = File.ReadAllText(file);
            char video = text[0], audio = text[1];
            bool wantsVideo = options.StreamsToLoad.HasFlag(MediaMode.Video);
            bool wantsAudio = options.StreamsToLoad.HasFlag(MediaMode.Audio);
            bool hasVideo = false, hasAudio = false;
            if (wantsVideo && video != '-')
            {
                if (video == knows) hasVideo = true;
                else if (!drops) return null;
            }

            if (wantsAudio && audio != '-')
            {
                if (audio == knows) hasAudio = true;
                else if (!drops) return null;
            }

            // Like FFmpegDecoderInfo, a reader is only returned for the streams that could be read; the fact that an
            // audio stream exists without a decoder is kept on the reader when another requested stream opened it.
            if (hasVideo || hasAudio)
                return new TestReader(hasVideo, hasAudio, hasAudio || !silent && drops && wantsAudio && audio != '-');

            // No current decoder returns this empty reader. Exercise the reported but unreadable stream branch.
            return reportsEmptyAudio && drops && wantsAudio && audio != '-'
                ? new TestReader(false, false, hasAudioStream: true)
                : null;
        }
    }

    // The picture of the file cannot be decoded for a moment, as FFmpegReader reports when its video decoder is not created.
    private sealed class MoodyDecoder : IDecoderInfo
    {
        public bool VideoFails { get; set; } = true;

        public string Name => "moody";

        public IEnumerable<string> VideoExtensions() => [".moody"];

        public IEnumerable<string> AudioExtensions() => [".moody"];

        public MediaReader? Open(string file, MediaOptions options)
        {
            bool video = options.StreamsToLoad.HasFlag(MediaMode.Video) && !VideoFails;
            bool audio = options.StreamsToLoad.HasFlag(MediaMode.Audio);
            // Like FFmpegReader, a video whose decoder cannot be created still answers with a reader, without the picture.
            return new TestReader(video, audio, audio);
        }
    }

    private sealed class ContentLinkDecoder : IDecoderInfo
    {
        public string Name => nameof(ContentLinkDecoder);

        public IEnumerable<string> VideoExtensions() => [".link"];

        public IEnumerable<string> AudioExtensions() => [".link"];

        public MediaReader? Open(string file, MediaOptions options)
            => File.ReadAllText(file).StartsWith("good", StringComparison.Ordinal) ? new TestReader(true, true) : null;
    }

    private sealed class CountingDecoder : IDecoderInfo
    {
        private int _openCount;

        public bool Refuse { get; set; }

        public int OpenCount => Volatile.Read(ref _openCount);

        public string Name => nameof(CountingDecoder);

        public IEnumerable<string> VideoExtensions() => [".wav", ".memory"];

        public IEnumerable<string> AudioExtensions() => [".wav", ".memory"];

        public MediaReader? Open(string file, MediaOptions options)
        {
            Interlocked.Increment(ref _openCount);
            return Refuse ? null : new TestReader(true, true);
        }
    }

    private sealed class OtherDecoder : IDecoderInfo
    {
        public string Name => nameof(OtherDecoder);

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options) => null;
    }

    public enum AnswerKind
    {
        Opens,
        Refuses,
        NoSound,
    }

    private sealed class CancelGroupDecoder(AnswerKind answer) : IDecoderInfo
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _openCount;

        public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int OpenCount => Volatile.Read(ref _openCount);

        public string Name => $"{nameof(CancelGroupDecoder)}-{answer}";

        public IEnumerable<string> VideoExtensions() => [".group"];

        public IEnumerable<string> AudioExtensions() => [".group"];

        public void Release() => _gate.Set();

        public MediaReader? Open(string file, MediaOptions options)
        {
            int count = Interlocked.Increment(ref _openCount);
            if (count == 4) FourStarted.TrySetResult();
            if (count <= 4) _gate.Wait(TestLimits.Hang);
            return answer switch
            {
                AnswerKind.Opens => new TestReader(
                    options.StreamsToLoad.HasFlag(MediaMode.Video),
                    options.StreamsToLoad.HasFlag(MediaMode.Audio),
                    options.StreamsToLoad.HasFlag(MediaMode.Audio)),
                AnswerKind.Refuses => null,
                AnswerKind.NoSound => options.StreamsToLoad.HasFlag(MediaMode.Video)
                    ? new TestReader(true, false, false)
                    : null,
                _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
            };
        }
    }

    // Refuses a fifth opening at once, as a decoder short of memory or of the graphics card does. It holds its openings until
    // it is released: a limit of its own could free the places just before a test stops waiting for something that has to
    // happen while they are held, and a check that went on waiting for a place would then look cancelled.
    private sealed class LimitDecoder(bool passes = true) : IDecoderInfo
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _openCount;
        private int _active;
        private int _peak;

        public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int OpenCount => Volatile.Read(ref _openCount);

        public int Peak => Volatile.Read(ref _peak);

        public string Name => nameof(LimitDecoder);

        public IEnumerable<string> VideoExtensions() => [".limit"];

        public IEnumerable<string> AudioExtensions() => [".limit"];

        public void Release() => _gate.Set();

        public MediaReader? Open(string file, MediaOptions options)
        {
            int count = Interlocked.Increment(ref _openCount);
            int active = Interlocked.Increment(ref _active);
            int seen;
            while ((seen = Volatile.Read(ref _peak)) < active
                   && Interlocked.CompareExchange(ref _peak, active, seen) != seen)
            {
            }

            try
            {
                if (count == 4) FourStarted.TrySetResult();
                if (active > MediaCheck.MaxDecoders) return null;
                if (Path.GetFileName(file) != "good.limit") _gate.Wait();
                if (!passes) return null;
                return new TestReader(
                    options.StreamsToLoad.HasFlag(MediaMode.Video),
                    options.StreamsToLoad.HasFlag(MediaMode.Audio),
                    options.StreamsToLoad.HasFlag(MediaMode.Audio));
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    private sealed class ThrowingDecoder : IDecoderInfo
    {
        public string Name => nameof(ThrowingDecoder);

        public IEnumerable<string> VideoExtensions() => [".throw"];

        public IEnumerable<string> AudioExtensions() => [".throw"];

        public MediaReader? Open(string file, MediaOptions options)
            => throw new InvalidOperationException("The decoder could not open the file.");
    }

    private sealed class ShapeDecoder : IDecoderInfo
    {
        public string Name => nameof(ShapeDecoder);

        public IEnumerable<string> VideoExtensions() => [".video", ".audio"];

        public IEnumerable<string> AudioExtensions() => [".video", ".audio"];

        public MediaReader? Open(string file, MediaOptions options)
        {
            bool hasVideo = Path.GetExtension(file).Equals(".video", StringComparison.OrdinalIgnoreCase);
            bool hasAudio = Path.GetExtension(file).Equals(".audio", StringComparison.OrdinalIgnoreCase);
            bool wantsVideo = options.StreamsToLoad.HasFlag(MediaMode.Video) && hasVideo;
            bool wantsAudio = options.StreamsToLoad.HasFlag(MediaMode.Audio) && hasAudio;
            return wantsVideo || wantsAudio ? new TestReader(wantsVideo, wantsAudio) : null;
        }
    }

    private sealed class TestReader(bool hasVideo, bool hasAudio, bool? hasAudioStream = null) : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test", 1, new PixelSize(8, 8), new Rational(30, 1)) { Duration = new Rational(1, 1) };

        public override AudioStreamInfo AudioInfo { get; } =
            new("test", new Rational(1, 1), 44100, 2) { ChannelLayout = AudioChannelLayout.Stereo };

        public override bool HasVideo { get; } = hasVideo;

        public override bool HasAudio { get; } = hasAudio;

        internal override bool HasAudioStream => hasAudioStream ?? HasAudio;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
