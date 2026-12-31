using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// Delay Animation applies its child to each target at that target's own earlier time, which after a split lies before
// the start of the back piece. What the child's brush shows plays on there as the uncut element played it (#6435).
[TestFixture]
public sealed class ElementSplitDelayAnimationTests
{
    private const int TargetCount = 3;

    private static readonly Rational s_rate = new(30);
    private static readonly MediaTime s_start = MediaTime.FromSeconds(1);
    private static readonly MediaTime s_length = MediaTime.FromSeconds(1.6);

    // Delays of 0, 1 and 2 ranks: on a frame, off a frame, past the start of every piece, spread over a total, into the
    // future and none.
    private static readonly (float Delay, DelayAnimationMode Mode)[] s_delays =
    [
        (400, DelayAnimationMode.PerStep),
        (700, DelayAnimationMode.PerStep),
        (1500, DelayAnimationMode.PerStep),
        (1000, DelayAnimationMode.Total),
        (-300, DelayAnimationMode.PerStep),
        (0, DelayAnimationMode.PerStep),
    ];

    private static readonly string[] s_media = ["video 100", "video 50", "video 150", "video keyed", "scene"];

    // Cuts in seconds from the element's start, in the order they are made. The third and fourth fall on the 8 fps grid.
    private static readonly double[][] s_cuts =
    [
        [0.8], [0.807], [0.5, 1.25], [1.25, 0.5], [0.4, 0.9, 1.3], [1.3, 0.9, 0.413],
    ];

    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private SceneHistoryHarness _harness = null!;
    private ElementStructureService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("beutl_split_delay", start: MediaTime.Zero,
            duration: MediaTime.FromSeconds(60));
        _service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders);
        var project = new Project();
        new TestHierarchicalRoot().HierarchicalChildren.Add(project);
        project.Items.Add(_harness.Scene);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    private enum Placement
    {
        Direct,
        Group,
        FasterController,
        SlowerController,
        ControllerOffset,
        ControllerWait,
        ControllerFrameRate,
    }

    private sealed record Case(
        string Media, double Offset, bool Loop, float Delay, DelayAnimationMode Mode, Placement Placement, bool VideoHost);

    private sealed record Sources(VideoSource Long, VideoSource Short, Scene Inner);

    [Test]
    public void Split_DelayedBrushVideo_BothTargetsReadTheUncutSourcePosition()
    {
        var shape = new RectShape
        {
            Width = { Value = 80 },
            Height = { Value = 80 },
            FilterEffect =
            {
                Value = new FilterEffectGroup
                {
                    Children =
                    {
                        new SplitEffect { HorizontalDivisions = { Value = 2 }, VerticalDivisions = { Value = 1 } },
                        Delayed(1000, DelayAnimationMode.PerStep, TrimTestMedia.CreateVideo(10)),
                    }
                }
            }
        };
        Element element = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(5));
        element.AddObject(shape);
        _harness.History.Commit("Setup");
        var cut = MediaTime.FromSeconds(2);
        MediaTime[] times = [cut, MediaTime.FromSeconds(2.1), MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)];
        double[][] uncut = DrawnPositions(times);
        Assert.That(uncut[0], Is.EqualTo(new[] { 2.0, 1.0 }).Within(1e-6), "uncut");

        _service.Split(_harness.Scene, [element], cut);

        // Drawing one renderer through these times also reconciles the parts that the first of them created.
        Assert.That(DrawnPositions(times), Is.EqualTo(uncut).Within(1e-6), "after the split");

        // A project split before this change saved no history, and draws as it did.
        var back = (RectShape)_harness.Scene.Children.Single(e => e != element).Objects.Single();
        ((FilterEffectGroup)back.FilterEffect.Value!).Children.OfType<DelayAnimationEffect>().Single()
            .ContinuedDuration.Value = MediaTime.Zero;
        Assert.That(DrawnPositions([cut])[0], Is.EqualTo(new[] { 2.0, 11.0 }).Within(1e-6), "without history");
    }

    [Test]
    public void ChangedHistory_RedrawsTheEffect()
    {
        var delay = new DelayAnimationEffect();
        var context = new CompositionContext(MediaTime.Zero);
        using var resource = (DelayAnimationEffect.Resource)delay.ToResource(context);
        int version = resource.Version;

        delay.ContinuedDuration.Value = MediaTime.FromSeconds(1);
        bool changed = false;
        resource.Reconcile(delay, context, ref changed);

        Assert.That(resource.Version, Is.GreaterThan(version));
    }

    [Test]
    public void Split_EveryTargetOfEveryFrame_ReadsWhatTheUncutElementRead()
    {
        Sources sources = CreateSources();
        var failures = new List<string>();
        foreach ((Case value, double[][] cutSets) in Cases())
        {
            Element element = Build(value, sources);
            MediaTime[] times = SampleTimes(value, cutSets);
            double[][] uncut = ReadParts(times);
            foreach (double[] cuts in cutSets)
            {
                Cut(element, cuts);
                AddDifference(failures, $"{value} cuts={string.Join('/', cuts)}", times, uncut, ReadParts(times));
                foreach (double _ in cuts) _harness.History.Undo();
                Assert.That(_harness.Scene.Children, Has.Count.EqualTo(1));
            }

            Clear();
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures.Take(12)));
    }

    [TestCase("video 150", "Direct", false, 700f, DelayAnimationMode.PerStep)]
    [TestCase("video keyed", "Group", true, 1500f, DelayAnimationMode.PerStep)]
    [TestCase("scene", "ControllerOffset", false, 1000f, DelayAnimationMode.Total)]
    [TestCase("video 50", "ControllerFrameRate", true, 400f, DelayAnimationMode.PerStep)]
    public void Split_UndoRedoAndReopenedPieces_KeepTheRule(
        string media, string placement, bool videoHost, float delay, DelayAnimationMode mode)
    {
        var value = new Case(media, 1.5, false, delay, mode, Enum.Parse<Placement>(placement), videoHost);
        double[] cuts = [0.5, 1.25];
        Element element = Build(value, CreateSources());
        MediaTime[] times = SampleTimes(value, [cuts]);
        double[][] uncut = ReadParts(times);
        string saved = SavedElements();
        var failures = new List<string>();

        Cut(element, cuts);
        AddDifference(failures, "split", times, uncut, ReadParts(times));
        foreach (double _ in cuts) _harness.History.Undo();
        Assert.That(SavedElements(), Is.EqualTo(saved));
        AddDifference(failures, "undone", times, uncut, ReadParts(times));
        foreach (double _ in cuts) _harness.History.Redo();
        AddDifference(failures, "redone", times, uncut, ReadParts(times));
        Reopen();
        AddDifference(failures, "reopened", times, uncut, ReadParts(times));

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [TestCase("silence")]
    [TestCase("roll")]
    [TestCase("slide")]
    public void Split_ThenMoveTheCuts_KeepsTheRule(string edit)
    {
        Sources sources = CreateSources();
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        var failures = new List<string>();
        // Roll and slide keep the source in place by its offset alone, so a keyed speed moves even without a delay.
        foreach (string media in edit == "silence" ? ["video 150", "video keyed", "scene"] : new[] { "video 150", "scene" })
        {
            var value = new Case(media, 1.5, false, 700, DelayAnimationMode.PerStep, Placement.Group, false);
            Element element = Build(value, sources);
            // The cuts below move between these.
            MediaTime[] times = SampleTimes(value, [[0.3, 0.5, 0.8, 1.0, 1.2]]);
            double[][] uncut = ReadParts(times);
            switch (edit)
            {
                case "silence":
                    var range = new TimeRange(s_start + MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.3));
                    new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
                        .Apply(_harness.Scene, element, [range], SilenceSplitMode.SplitOnly, false);
                    Assert.That(_harness.Scene.Children, Has.Count.EqualTo(3));
                    AddDifference(failures, $"{media} split", times, uncut, ReadParts(times));
                    break;
                case "roll":
                    Cut(element, [0.8]);
                    Element back = _harness.Scene.Children.Single(e => e != element);
                    foreach (double delta in new[] { 0.2, -0.7 })
                    {
                        Assert.That(resize.Roll(_harness.Scene, [new(element, back)], MediaTime.FromSeconds(delta)), Is.True);
                        AddDifference(failures, $"{media} rolled {delta}", times, uncut, ReadParts(times));
                    }

                    break;
                default:
                    Cut(element, [0.5, 1.0]);
                    Element[] pieces = [.. _harness.Scene.Children.OrderBy(e => e.Start.Value)];
                    Element middle = pieces[1];
                    ElementSlideLane lane = new(pieces[0], [middle], pieces[2]);
                    foreach (double delta in new[] { 0.2, -0.4 })
                    {
                        MediaTime from = middle.Start.Value;
                        Assert.That(resize.Slide(_harness.Scene, [lane], MediaTime.FromSeconds(delta)), Is.True);
                        TimeRange slid = middle.Range;
                        MediaTime moved = slid.Start - from;
                        double[][] after = ReadParts(times);
                        _harness.History.Undo();
                        // The middle takes its content along, and the pieces around it keep their source in place.
                        double[][] carried = ReadParts(
                            [.. times.Select(time => slid.Contains(time) ? time - moved : time)]);
                        _harness.History.Redo();
                        double[][] expected = [.. times.Select((time, i) => slid.Contains(time) ? carried[i] : uncut[i])];
                        AddDifference(failures, $"{media} slid {delta}", times, expected, after);
                    }

                    break;
            }

            Clear();
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [Test]
    public void Resize_TheLeftEdge_MovesTheDelayedSourceWithIt()
    {
        Sources sources = CreateSources();
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        var failures = new List<string>();
        foreach (string media in new[] { "video 150", "video keyed" })
        {
            var value = new Case(media, 1.5, false, 700, DelayAnimationMode.PerStep, Placement.Group, false);
            Element element = Build(value, sources);
            Cut(element, [0.8]);
            Element back = _harness.Scene.Children.Single(e => e != element);
            _harness.Scene.Children.Remove(element);
            _harness.History.Commit("Remove the front");
            MediaTime cut = back.Start.Value;
            MediaTime end = back.Range.End;
            MediaTime[] times = [.. Enumerable.Range(0, 24).Select(frame => cut + MediaTime.FromFrames(frame, s_rate))];
            double[][] before = ReadParts(times);
            foreach (double delta in new[] { -0.3, 0.2 })
            {
                MediaTime start = cut + MediaTime.FromSeconds(delta);
                resize.Resize(_harness.Scene, [new(back, start, end - start, back.ZIndex.Value)]);
                MediaTime[] moved = [.. times.Select(time => time + (start - cut)).Where(time => time < end)];
                AddDifference(failures, $"{media} resized {delta}", moved, before, ReadParts(moved));
                _harness.History.Undo();
            }

            Clear();
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    // A child with a range of its own, and what another element holds, did not move with the cut, so they read as they
    // did before: as with no history, which is what a project split before this change has.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_WhatTheCutDidNotMove_ReadsAsBefore(bool keyed)
    {
        Sources sources = CreateSources();
        var failures = new List<string>();
        var cut = MediaTime.FromSeconds(0.5);
        MediaTime[] times = [.. Enumerable.Range(0, 48).Select(frame => s_start + MediaTime.FromFrames(frame, s_rate))];

        SourceVideo anchored = NewVideo(sources.Long, keyed);
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(s_start + cut, s_length);
        Check("anchored child", anchored);

        SourceVideo other = NewVideo(sources.Long, keyed);
        _harness.AddElement(s_start + cut, s_length, zIndex: 1).AddObject(other);
        Check("presented drawable",
            new DrawablePresenter { Target = { Expression = Expression.CreateReference<Drawable>(other.Id.Value) } });
        Clear();

        // A Delay Animation that another element holds, with the history of that element's own split.
        Element holder = _harness.AddElement(s_start, s_length, zIndex: 1);
        holder.AddObject(new RectShape
        {
            FilterEffect = { Value = Delayed(400, DelayAnimationMode.PerStep, NewVideo(sources.Long, keyed)) },
        });
        _harness.History.Commit("Setup");
        _service.Split(_harness.Scene, [holder], s_start + cut);
        Element heldBack = _harness.Scene.Children.Single(e => e != holder);
        heldBack.IsEnabled.Value = false;
        DelayAnimationEffect effect = DelayOf(heldBack);
        _harness.Scene.Children.Remove(holder);
        var presenter = new FilterEffectPresenter
        {
            Target = { Expression = Expression.CreateReference<FilterEffect>(effect.Id.Value) },
        };
        _harness.AddElement(s_start + cut, s_length).AddObject(new RectShape { FilterEffect = { Value = presenter } });
        _harness.History.Commit("Setup");
        Assert.That(effect.ContinuedDuration.Value, Is.EqualTo(cut));
        MediaTime[] shown = [.. times.Where(time => time >= s_start + cut)];
        CompareWithoutHistory("presented effect", effect, shown);

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));

        void Check(string label, Drawable brush)
        {
            Element element = _harness.AddElement(s_start, s_length);
            element.AddObject(new RectShape { FilterEffect = { Value = Delayed(400, DelayAnimationMode.PerStep, brush) } });
            _harness.History.Commit("Setup");
            double[][] uncut = ReadParts(times);
            Cut(element, [cut.ToSeconds()]);
            Element back = _harness.Scene.Children.Single(e => e != element && e.ZIndex.Value == 0);
            // A keyed child of its own also has its keys moved by the split, with or without a Delay Animation.
            if (!keyed) AddDifference(failures, label, times, uncut, ReadParts(times));
            CompareWithoutHistory(label, DelayOf(back), times);
            _harness.Scene.Children.Remove(element);
            _harness.Scene.Children.Remove(back);
            _harness.History.Commit("Remove");
        }

        void CompareWithoutHistory(string label, DelayAnimationEffect delay, MediaTime[] at)
        {
            double[][] read = ReadParts(at);
            MediaTime history = delay.ContinuedDuration.Value;
            delay.ContinuedDuration.Value = MediaTime.Zero;
            AddDifference(failures, $"{label} without history", at, ReadParts(at), read);
            delay.ContinuedDuration.Value = history;
        }

        static DelayAnimationEffect DelayOf(Element element)
            => (DelayAnimationEffect)((RectShape)element.Objects.Single()).FilterEffect.Value!;
    }

    // A brush with copies of its own reaches past the end of its element and before its start. In every part those
    // copies show what the uncut element showed there, also under a time controller.
    [Test]
    public void Split_DelayedBrushWithCopies_ShowsWhatTheUncutElementShowed()
    {
        Sources sources = CreateSources();
        var failures = new List<string>();
        double[][] cutSets = [[0.8], [0.5, 1.25]];
        foreach (Placement placement in new[] { Placement.ControllerOffset, Placement.ControllerWait })
            foreach (float interval in new[] { 0.1f, -0.1f })
                foreach (float delay in new[] { 0f, -400f })
                {
                    var value = new Case("video 100", 1.5, false, delay, DelayAnimationMode.PerStep, placement, false);
                    Element element = Build(value, sources);
                    RectShape host = element.Objects.OfType<RectShape>().Single();
                    var blend = (BlendEffect)((DelayAnimationEffect)host.FilterEffect.Value!).Effect.Value!;
                    var video = (SourceVideo)((DrawableBrush)blend.Brush.Value!).Drawable.Value!;
                    video.FilterEffect.Value = new Echo { Interval = { Value = interval } };
                    _harness.History.Commit("Add copies");
                    MediaTime[] times = SampleTimes(value, cutSets);
                    double[][] uncut = ReadParts(times, ReadCopies);
                    foreach (double[] cuts in cutSets)
                    {
                        Cut(element, cuts);
                        AddDifference(failures, $"{value} copies every {interval} s, cuts={string.Join('/', cuts)}", times,
                            uncut, ReadParts(times, ReadCopies));
                        foreach (double _ in cuts) _harness.History.Undo();
                        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(1));
                    }

                    Clear();
                }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // #6763: a brush that follows a video of another element, which has not begun yet, starts there with that video, as it
    // does in the uncut element.
    [Test]
    public void Split_DelayedBrushThatFollowsALaterElement_ReadsWhatTheUncutElementRead()
    {
        Sources sources = CreateSources();
        var failures = new List<string>();
        double[][] cutSets = [[0.8], [0.5, 1.25]];
        static DrawableTimeController Wait() => new() { OffsetPosition = { Value = MediaTime.FromSeconds(-0.5) } };
        static DrawableTimeController Rate() => new() { FrameRate = { Value = 8 } };
        (string Name, Func<DrawableTimeController[]> Create)[] controllers =
        [
            ("wait", () => [Wait()]),
            ("frame rate", () => [Rate()]),
            ("wait with a range", () =>
            {
                DrawableTimeController controller = Wait();
                controller.AdjustTimeRange.Value = true;
                return [controller];
            }),
            ("nested", () => [Wait(), Rate()]),
        ];
        foreach ((string name, Func<DrawableTimeController[]> create) in controllers)
        {
            foreach (float delay in new[] { -400f, -200f, 0f, 200f, 400f })
            {
                SourceVideo later = NewVideo(sources.Long, keyed: false);
                _harness.AddElement(MediaTime.FromSeconds(2.2), s_length, zIndex: 1).AddObject(later);
                var follower = new DrawableTimeController { AdjustTimeRange = { Value = true } };
                follower.Target.Expression = Expression.CreateReference<Drawable>(later.Id.Value);
                Element element = _harness.AddElement(s_start, s_length);
                element.AddObject(new SourceVideo
                {
                    Source = { Value = sources.Long },
                    FilterEffect = { Value = Delayed(delay, DelayAnimationMode.PerStep, follower) },
                });
                foreach (DrawableTimeController controller in create()) element.AddObject(controller);
                _harness.History.Commit("Setup");
                var value = new Case("video 100", 0, false, delay, DelayAnimationMode.PerStep, Placement.Direct, true);
                MediaTime[] times = SampleTimes(value, cutSets);
                double[][] uncut = ReadParts(times);
                foreach (double[] cuts in cutSets)
                {
                    Cut(element, cuts);
                    AddDifference(failures, $"{name}, delay {delay}, cuts={string.Join('/', cuts)}", times, uncut, ReadParts(times));
                    foreach (double _ in cuts) _harness.History.Undo();
                    Assert.That(_harness.Scene.Children, Has.Count.EqualTo(2));
                }

                Clear();
            }
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [Test]
    public void Split_OnlyTheBackPieceSavesTheHistory()
    {
        Element element = _harness.AddElement(s_start, s_length);
        element.AddObject(new RectShape
        {
            FilterEffect = { Value = Delayed(400, DelayAnimationMode.PerStep, TrimTestMedia.CreateVideo(10)) },
        });
        _harness.History.Commit("Setup");
        const string key = nameof(DelayAnimationEffect.ContinuedDuration);
        Assert.That(CoreSerializer.SerializeToJsonObject(element).ToString(), Does.Not.Contain(key));

        _service.Split(_harness.Scene, [element], s_start + MediaTime.FromSeconds(0.8));

        Element back = _harness.Scene.Children.Single(e => e != element);
        Assert.That(CoreSerializer.SerializeToJsonObject(element).ToString(), Does.Not.Contain(key));
        Assert.That(CoreSerializer.SerializeToJsonObject(back).ToString(), Does.Contain(key));
        Reopen();
        var reopened = (RectShape)_harness.Scene.Children.MaxBy(e => e.Start.Value)!.Objects.Single();
        Assert.That(((DelayAnimationEffect)reopened.FilterEffect.Value!).ContinuedDuration.Value,
            Is.EqualTo(MediaTime.FromSeconds(0.8)));
    }

    // A placement gives the scene the Delay Animation's child, or only the video in its brush. Those run on the
    // placement's clock, on which a cut in the scene moves nothing.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_DelayedContentFromAPlacement_ReadsWhatTheUncutElementRead(bool onlyTheVideo)
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(30) },
            OffsetPosition = { Value = MediaTime.FromSeconds(1.5) },
        };
        var delay = new DelayAnimationEffect { Delay = { Value = 500 } };
        EngineObject sceneHolder;
        EngineObject placedHolder;
        string property;
        if (onlyTheVideo)
        {
            property = nameof(DrawableBrush.Drawable);
            sceneHolder = new DrawableBrush(new RectShape());
            placedHolder = new DrawableBrush(video);
            var brush = new DrawableBrush();
            brush.Drawable.Expression = new ReferenceExpression<Drawable?>(sceneHolder.Id.Value, property);
            delay.Effect.Value = new BlendEffect { Brush = { Value = brush } };
        }
        else
        {
            property = nameof(RectShape.FilterEffect);
            sceneHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
            placedHolder = new RectShape
            {
                FilterEffect = { Value = new BlendEffect { Brush = { Value = new DrawableBrush(video) } } },
            };
            delay.Effect.Expression = new ReferenceExpression<FilterEffect?>(sceneHolder.Id.Value, property);
        }

        var input = new SceneInput { Name = { Value = "Given" } };
        input.PropertyNames.Add(property);
        input.Holder.Value = sceneHolder;
        _harness.Scene.Inputs.Add(input);
        Element element = _harness.AddElement(s_start, MediaTime.FromSeconds(3));
        element.AddObject(new RectShape { FilterEffect = { Value = delay } });
        _harness.History.Commit("Setup");

        var outer = new Scene(100, 100, "outer")
        {
            Uri = new Uri(Path.Combine(_harness.BasePath, "outer.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        _harness.Scene.FindHierarchicalParent<Project>()!.Items.Add(outer);
        var placed = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(0.7) } };
        placed.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, _harness.Scene);
        var given = new SceneInputValue { InputId = { Value = input.Id.Value } };
        given.PropertyNames.Add(property);
        given.Holder.Value = placedHolder;
        placed.InputValues.Add(given);
        var placement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(8) },
            Uri = new Uri(Path.Combine(_harness.BasePath, "placement.belm")),
        };
        placement.AddObject(placed);
        outer.Children.Add(placement);

        // The scene's time t is shown at t + 1.3 s, where the video is at t - 0.7 s plus its 1.5 s offset.
        MediaTime[] times = [.. new[] { 1.79, 1.8, 1.9, 2.5, 3.5 }.Select(time => MediaTime.FromSeconds(time + 1.3))];
        double[][] uncut = ReadPlacedParts(outer, times);
        Assert.That(uncut[3], Is.EqualTo(new[] { 3.3, 2.8, 2.3 }).Within(1e-6), "uncut, at the scene's 2.5 s");

        _service.Split(_harness.Scene, [element], s_start + MediaTime.FromSeconds(0.8));

        Element back = _harness.Scene.Children.Single(e => e != element);
        var split = (DelayAnimationEffect)((RectShape)back.Objects.Single()).FilterEffect.Value!;
        Assert.That(split.ContinuedDuration.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)), "history");
        Assert.That(ReadPlacedParts(outer, times), Is.EqualTo(uncut).Within(1e-6), "after the split");
    }

    private static IEnumerable<(Case Value, double[][] Cuts)> Cases()
    {
        int index = 0;
        foreach ((float delay, DelayAnimationMode mode) in s_delays)
        {
            foreach (string media in s_media)
            {
                // Every media meets every placement once, and each delay meets every list of cuts.
                var placement = (Placement)(index % 7);
                double[][] cuts = [s_cuts[index % 6], s_cuts[(index + 3) % 6]];
                // Under a controller that changes its speed, a split measures the history of a drawable without media of
                // its own in element time, so a video in its brush is read elsewhere than uncut, as in Echo's copies on
                // main. A video host measures the history on its own clock.
                bool videoHost = placement is Placement.FasterController or Placement.SlowerController || index % 2 == 0;
                // Also without any delay, a brush video with a keyed speed reads another position after a split under a
                // controller that waits, or that holds a frame rate while a cut falls inside one of its steps.
                if (media == "video keyed" && placement == Placement.ControllerWait) placement = Placement.ControllerOffset;
                if (media == "video keyed" && placement == Placement.ControllerFrameRate) cuts = [s_cuts[2], s_cuts[3]];
                double offset = index / 2 % 2 * 1.5;
                yield return (new Case(media, offset, index / 3 % 2 == 0, delay, mode, placement, videoHost), cuts);
                index++;
            }
        }
    }

    private Sources CreateSources()
    {
        var inner = new Scene(100, 100, "inner")
        {
            Uri = new Uri(Path.Combine(_harness.BasePath, "inner.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(10) },
            Uri = new Uri(Path.Combine(_harness.BasePath, "inner.belm")),
        };
        element.AddObject(new RectShape());
        inner.Children.Add(element);
        return new Sources(TrimTestMedia.CreateVideoSource(30), TrimTestMedia.CreateVideoSource(1), inner);
    }

    private static SourceVideo NewVideo(VideoSource source, bool keyed)
    {
        var video = new SourceVideo { Source = { Value = source }, OffsetPosition = { Value = MediaTime.FromSeconds(1.5) } };
        if (keyed) video.Speed.SetKeyFrameAnimation(KeyedSpeed());
        return video;
    }

    private Element Build(Case value, Sources sources)
    {
        Drawable brush;
        if (value.Media == "scene")
        {
            var scene = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(value.Offset) } };
            scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, sources.Inner);
            brush = scene;
        }
        else
        {
            var video = new SourceVideo
            {
                Source = { Value = value.Loop ? sources.Short : sources.Long },
                OffsetPosition = { Value = MediaTime.FromSeconds(value.Offset) },
                IsLoop = { Value = value.Loop },
            };
            if (value.Media == "video keyed")
                video.Speed.SetKeyFrameAnimation(KeyedSpeed());
            else
                video.Speed.Value = float.Parse(value.Media.AsSpan("video ".Length));
            brush = video;
        }

        Drawable host = value.VideoHost ? new SourceVideo { Source = { Value = sources.Long } } : new RectShape();
        DelayAnimationEffect delay = Delayed(value.Delay, value.Mode, brush);
        if (value.Placement == Placement.Group)
            ((FilterEffectGroup)host.FilterEffect.Value!).Children.Add(delay);
        else
            host.FilterEffect.Value = delay;

        Element element = _harness.AddElement(s_start, s_length);
        element.AddObject(host);
        DrawableTimeController? controller = value.Placement switch
        {
            Placement.FasterController => new() { Speed = { Value = 200 } },
            Placement.SlowerController => new() { Speed = { Value = 50 } },
            Placement.ControllerOffset => new() { OffsetPosition = { Value = MediaTime.FromSeconds(0.5) } },
            Placement.ControllerWait => new() { OffsetPosition = { Value = MediaTime.FromSeconds(-0.5) } },
            Placement.ControllerFrameRate => new() { FrameRate = { Value = 8 } },
            _ => null,
        };
        if (controller != null) element.AddObject(controller);
        _harness.History.Commit("Setup");
        return element;
    }

    // Every frame of the element, and the times at which a target's delayed time is just before, on and just after the
    // start of the element and of each piece.
    private static MediaTime[] SampleTimes(Case value, double[][] cutSets)
    {
        var times = new SortedSet<MediaTime>(Enumerable.Range(0, (int)Math.Round(s_length.ToSeconds() * 30))
            .Select(frame => s_start + MediaTime.FromFrames(frame, s_rate)));
        double[] starts = [0, .. cutSets.SelectMany(cuts => cuts)];
        float[] delays = value.Mode == DelayAnimationMode.Total
            ? [value.Delay / 2, value.Delay]
            : [value.Delay, value.Delay * 2];
        // A millisecond, not a flick: at the uncut element's start the end-relative reading jumps to the end of the file.
        var near = MediaTime.FromSeconds(0.001);
        foreach (MediaTime delayed in delays.Select(delay => MediaTime.FromSeconds(delay / 1000d)))
        {
            foreach (MediaTime at in starts.Select(start => s_start + MediaTime.FromSeconds(start) + delayed))
            {
                foreach (MediaTime time in new[] { at - near, at, at + near })
                {
                    if (time >= s_start && time < s_start + s_length) times.Add(time);
                }
            }
        }

        return [.. times];
    }

    private static DelayAnimationEffect Delayed(float delay, DelayAnimationMode mode, Drawable brush)
        => new()
        {
            Delay = { Value = delay },
            DelayMode = { Value = mode },
            Effect = { Value = new BlendEffect { Brush = { Value = new DrawableBrush(brush) } } },
        };

    private static KeyFrameAnimation<float> KeyedSpeed()
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 40 } });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1.2) },
            Value = { Value = 180 },
            Easing = { Value = new LinearEasing() },
        });
        return animation;
    }

    // Makes the cuts, in seconds from the element's start, on whichever piece holds each.
    private void Cut(Element element, double[] cuts)
    {
        MediaTime start = element.Start.Value;
        foreach (double cut in cuts)
        {
            MediaTime at = start + MediaTime.FromSeconds(cut);
            Element piece = _harness.Scene.Children.Single(
                e => e.ZIndex.Value == element.ZIndex.Value && e.Start.Value < at && at < e.Range.End);
            _service.Split(_harness.Scene, [piece], at);
        }
    }

    private void Clear()
    {
        _harness.Scene.Children.Clear();
        _harness.History.Commit("Clear");
    }

    private void Reopen()
    {
        Element[] reopened = [.. _harness.Scene.Children.Select(element =>
        {
            var copy = (Element)CoreSerializer.DeserializeFromJsonObject(
                CoreSerializer.SerializeToJsonObject(element), typeof(Element));
            copy.Uri = element.Uri;
            return copy;
        })];
        _harness.Scene.Children.Clear();
        foreach (Element element in reopened) _harness.Scene.Children.Add(element);
    }

    private string SavedElements()
        => string.Join("\n", _harness.Scene.Children
            .OrderBy(element => element.Start.Value)
            .Select(element => CoreSerializer.SerializeToJsonObject(element).ToString()));

    // Names the first time and target at which what was read differs from what was expected.
    private static void AddDifference(
        List<string> failures, string label, MediaTime[] times, double[][] expected, double[][] actual)
    {
        for (int i = 0; i < times.Length; i++)
        {
            for (int target = 0; target < actual[i].Length; target++)
            {
                double before = expected[i][target];
                double after = actual[i][target];
                if (Math.Abs(before - after) <= 1e-6 || double.IsNaN(before) && double.IsNaN(after)) continue;

                failures.Add($"{label}: at {times[i].ToSeconds()} s target {target} read {after}, not {before}");
                return;
            }
        }
    }

    // Where in its file, or at what time in its scene, each target's brush is at each time.
    private double[][] ReadParts(
        MediaTime[] times, Func<FilterEffect.Resource, IEnumerable<double>>? read = null)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time => ReadParts(FindHost(compositor.EvaluateGraphics(time)), read))];
    }

    // The same as a placement of the scene in outer shows it, at outer's times.
    private static double[][] ReadPlacedParts(Scene outer, MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(outer);
        return [.. times.Select(time => ReadParts(FindHost(
            compositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().Single().Frame!.Value)))];
    }

    private static double[] ReadParts(
        Drawable.Resource host, Func<FilterEffect.Resource, IEnumerable<double>>? read = null)
    {
        DelayAnimationEffect.Resource delay = FindDelay(host.FilterEffect)!;

        // The parts are resolved as the effect runs. Empty targets draw nothing, and only create parts, so each time needs
        // new ones; the previous ones are kept until then, so that their media readers stay open.
        FilterEffect.Resource[] previous = [.. delay.DelayedResources];
        delay.DelayedResources.Clear();
        using var targets = new EffectTargets();
        for (int i = 0; i < TargetCount; i++) targets.Add(new EffectTarget());
        using var context = new FilterEffectContext(new Rect(0, 0, 100, 100));
        context.ApplyTransactional(delay);
        ((IFEItem_Custom)context.GetOrderedItems().Single()).Accepts(
            new CustomFilterEffectContext(targets, new(RenderIntent.Preview, RenderRequestPurpose.Auxiliary)));
        foreach (FilterEffect.Resource part in previous) part.Dispose();
        return [.. delay.DelayedResources.SelectMany(read ?? (part => [ReadPart(part)]))];
    }

    // Where in its file each copy of a target's brush video reads, and NaN for a copy that is not shown.
    private static IEnumerable<double> ReadCopies(FilterEffect.Resource part)
    {
        var brush = (DrawableBrush.Resource)((BlendEffect.Resource)part).Brush!;
        var echo = (Echo.Resource)((SourceVideo.Resource)brush.Drawable!).FilterEffect!;
        return echo.TimeSamples.Select(x => x.Sample.IsVisible && x.Sample.Resource is SourceVideo.Resource copy
            ? (copy.RequestedPosition + copy.OffsetPosition).ToSeconds()
            : double.NaN);
    }

    // The drawable on screen that applies a Delay Animation, through a time controller.
    private static Drawable.Resource FindHost(CompositionFrame frame)
        => frame.Objects.OfType<Drawable.Resource>()
            .Select(Unwrap)
            .Single(drawable => FindDelay(drawable.FilterEffect) != null);

    private static Drawable.Resource Unwrap(Drawable.Resource drawable)
        => drawable is DrawableTimeController.Resource { Target: { } target } ? Unwrap(target) : drawable;

    private static DelayAnimationEffect.Resource? FindDelay(FilterEffect.Resource? effect) => effect switch
    {
        DelayAnimationEffect.Resource delay => delay,
        FilterEffectGroup.Resource group => group.Children.Select(FindDelay).FirstOrDefault(found => found != null),
        FilterEffectPresenter.Resource presenter => FindDelay(presenter.Target),
        _ => null,
    };

    private static double ReadPart(FilterEffect.Resource part)
    {
        var brush = (DrawableBrush.Resource)((BlendEffect.Resource)part).Brush!;
        return brush.Drawable switch
        {
            SourceVideo.Resource video => (video.RequestedPosition + video.OffsetPosition).ToSeconds(),
            DrawablePresenter.Resource { Target: SourceVideo.Resource video }
                => (video.RequestedPosition + video.OffsetPosition).ToSeconds(),
            DrawableTimeController.Resource controller => controller.Target is SourceVideo.Resource video
                ? (video.RequestedPosition + video.OffsetPosition).ToSeconds()
                : double.NaN,
            SceneDrawable.Resource scene => scene.Frame is { } frame ? frame.Time.Start.ToSeconds() : double.NaN,
            var other => throw new InvalidOperationException($"Unexpected brush drawable {other?.GetType().Name}."),
        };
    }

    // What the drawn frames read, through both the creation and the reconciliation of the parts.
    private double[][] DrawnPositions(MediaTime[] times)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(100, 100);
            return times.Select(time =>
            {
                CompositionFrame frame = compositor.EvaluateGraphics(time);
                renderer.Render(frame);
                return FindDelay(FindHost(frame).FilterEffect)!.DelayedResources.Select(ReadPart).ToArray();
            }).ToArray();
        });
}
