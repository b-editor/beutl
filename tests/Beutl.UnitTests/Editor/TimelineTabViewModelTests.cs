using System.Numerics;
using System.Reactive.Linq;
using Beutl.Collections;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class TimelineTabViewModelTests
{
    [Test]
    public void DirectRazorModeSet_ClearsActiveTrimMode()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsSlipMode.Value = true;

        viewModel.IsRazorMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.True);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.False);
            Assert.That(viewModel.IsSlideMode.Value, Is.False);
        });
    }

    [Test]
    public void DirectTrimModeSet_ClearsRazorAndOtherTrimModes()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsRazorMode.Value = true;

        viewModel.IsRollMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.False);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.True);
            Assert.That(viewModel.IsSlideMode.Value, Is.False);
        });

        viewModel.IsSlideMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.False);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.False);
            Assert.That(viewModel.IsSlideMode.Value, Is.True);
        });
    }

    private static bool CanRun(TimelineTabViewModel viewModel, string id) =>
        TimelineTabExtension
            .Instance.ContextCommands.Single(definition => definition.Id == id)
            .CanRun(viewModel, new ContextCommandExecution(id));

    // The V/Escape gestures are shared by every Exit* command; the dispatcher relies on
    // CanExecute being true only for the active mode to fall through to the right one.
    [Test]
    public void CanExecute_ExitCommands_TrueOnlyForActiveMode()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsRollMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(CanRun(viewModel, "timeline.exitRollMode"), Is.True);
            Assert.That(CanRun(viewModel, "timeline.exitRazorMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlipMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlideMode"), Is.False);
        });
    }

    [Test]
    public void CanExecute_ExitCommands_AllFalseWhenNoModeActive()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();

        Assert.Multiple(() =>
        {
            Assert.That(CanRun(viewModel, "timeline.exitRazorMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlipMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitRollMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlideMode"), Is.False);
        });
    }

    // Growing to a distant row must also work with a live layer-top subscriber.
    [Test]
    public void CalculateLayerTop_DeepLayer_WithTrackedSubscriber_GrowsWithoutRecursing()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(1).Subscribe(_ => { });

        double top = viewModel.CalculateLayerTop(2000);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.LayerHeaders, Has.Count.GreaterThanOrEqualTo(2001));
            Assert.That(top, Is.EqualTo(viewModel.LayerHeaders.Take(2000).Sum(h => h.Height.Value)));
        });
    }

    // Subscribing to a row that does not exist yet must publish the completed sum.
    [Test]
    public void TrackedLayerTop_DeepSubscriber_EndsWithCompletedSum()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        double observed = double.NaN;
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(2000).Subscribe(v => observed = v);

        viewModel.CalculateLayerTop(2000);

        Assert.That(observed, Is.EqualTo(viewModel.LayerHeaders.Take(2000).Sum(h => h.Height.Value)));
    }

    [Test]
    public void ToLayerNumber_FarBelowLastHeader_WithTrackedSubscriber_GrowsWithoutRecursing()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(1).Subscribe(_ => { });
        double deepOffset = viewModel.CalculateLayerTop(1) * 2000;

        int layer = viewModel.ToLayerNumber(deepOffset);

        Assert.Multiple(() =>
        {
            Assert.That(layer, Is.GreaterThanOrEqualTo(2000));
            Assert.That(viewModel.LayerHeaders, Has.Count.GreaterThan(layer));
        });
    }

    // The options belong to the whole editor, so a layer count applied after the tab closed must not reach it.
    [Test]
    public void LayerCountChange_AfterDispose_LeavesTheClosedTabAlone()
    {
        TimelineTabViewModel viewModel = CreateViewModel();
        IReactiveProperty<TimelineOptions> options = viewModel.Options;
        viewModel.Dispose();

        Assert.DoesNotThrow(() => options.Value = options.Value with { MaxLayerCount = 5 });
        Assert.That(viewModel.LayerHeaders, Is.Empty);
    }

    // Dragging a layer header moves the clips and the TimelineLayer models in one history entry. Undo and redo
    // rewrite only the models, so the headers must keep Number == row and show the model on their row at every
    // step, and every clip must belong to the header of its row.
    [Test]
    public void MovingANamedLayerPastPlainRows_KeepsEveryHeaderOnItsRow_ThroughUndoAndRedo()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header");
        Element namedRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        TimelineLayer named = harness.AddLayer(0);
        named.Name.Value = "Named";
        named.IsAudioMuted.Value = true;
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(harness.Scene, new LayerMoveService(harness.History));

        LayerMovePlan plan = viewModel.LayerHeaders[0].MoveTo(2, [namedRowClip]);

        Assert.That(plan.IsNoop, Is.False);
        AssertHeadersShowTheirRows(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 0);

        Assert.That(harness.History.Redo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 0);
    }

    private static void AssertHeadersShowTheirRows(TimelineTabViewModel viewModel, int namedRow)
    {
        Assert.Multiple(() =>
        {
            for (int row = 0; row < viewModel.LayerHeaders.Count; row++)
            {
                LayerHeaderViewModel header = viewModel.LayerHeaders[row];
                Assert.That(header.Number, Is.EqualTo(row), $"the number of the header on row {row}");
                Assert.That(
                    header.Name.Value,
                    Is.EqualTo(row == namedRow ? "Named" : $"{row}"),
                    $"the name on row {row}"
                );
                Assert.That(header.IsAudioMuted.Value, Is.EqualTo(row == namedRow), $"the audio mute on row {row}");
            }

            foreach (Element child in viewModel.Scene.Children)
            {
                ElementViewModel element = viewModel.GetViewModelFor(child)!;
                int row = element.Model.ZIndex.Value;
                Assert.That(
                    element.LayerHeader.Value,
                    Is.SameAs(viewModel.LayerHeaders[row]),
                    $"the header of the clip on row {row}"
                );
            }
        });
    }

    // The name box hands what was typed to Rename when the edit ends. That names the layer on the row, so the name
    // is saved on its TimelineLayer: a move carries the name to the row the layer lands on, and undo takes back the
    // move and then the rename.
    [Test]
    public void ANameTypedIntoAHeader_MovesWithItsLayer_ThroughUndoAndRedo()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_rename");
        Element namedRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(
            harness.Scene,
            new LayerMoveService(harness.History),
            layerAttributeService: new LayerAttributeService(harness.History)
        );

        viewModel.LayerHeaders[0].Rename("Named");
        AssertHeaderNames(viewModel, namedRow: 0);

        viewModel.LayerHeaders[0].MoveTo(2, [namedRowClip]);
        AssertHeaderNames(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True, "undo the move");
        AssertHeaderNames(viewModel, namedRow: 0);

        Assert.That(harness.History.Undo(), Is.True, "undo the rename");
        AssertHeaderNames(viewModel, namedRow: null);

        Assert.That(harness.History.Redo(), Is.True, "redo the rename");
        AssertHeaderNames(viewModel, namedRow: 0);

        Assert.That(harness.History.Redo(), Is.True, "redo the move");
        AssertHeaderNames(viewModel, namedRow: 2);
    }

    // A header without a name shows the number of its row. Leaving the box with that number, or with only spaces,
    // names nothing, and clearing a name leaves no TimelineLayer behind when the name was all it held.
    [Test]
    public void TheRowNumberAndABlankName_NameNoLayer()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_blank_name");
        harness.AddElement(0);
        harness.AddElement(1);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(
            harness.Scene,
            layerAttributeService: new LayerAttributeService(harness.History)
        );
        LayerHeaderViewModel header = viewModel.LayerHeaders[1];
        int undoCount = harness.History.UndoCount;

        header.Rename(" 1 ");
        header.Rename("   ");
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("1"));
            Assert.That(harness.Scene.Layers, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount));
        });

        header.Rename(" Named ");
        header.Rename(string.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("1"));
            Assert.That(harness.Scene.Layers, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount + 2));
        });

        Assert.That(harness.History.Undo(), Is.True, "undo the clearing");
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("Named"));
            Assert.That(harness.Scene.Layers.Single().Name.Value, Is.EqualTo("Named"));
        });
    }

    // A header without a name shows the number of its row. Coloring the layer must not save that number as the
    // layer's name, or the layer would go on showing its old number on the row a move takes it to.
    [Test]
    public void ColoringALayerWithoutAName_KeepsItShowingItsRow_AfterAMove()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_color");
        Element coloredRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(
            harness.Scene,
            new LayerMoveService(harness.History),
            layerAttributeService: new LayerAttributeService(harness.History)
        );

        viewModel.LayerHeaders[0].SetColor(Avalonia.Media.Colors.Red);
        viewModel.LayerHeaders[0].MoveTo(2, [coloredRowClip]);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Scene.Layers.Single().Name.Value, Is.Empty);
            for (int row = 0; row < viewModel.LayerHeaders.Count; row++)
            {
                LayerHeaderViewModel header = viewModel.LayerHeaders[row];
                Assert.That(header.Name.Value, Is.EqualTo($"{row}"), $"the name on row {row}");
                Assert.That(
                    header.Color.Value == Avalonia.Media.Colors.Red,
                    Is.EqualTo(row == 2),
                    $"the color on row {row}"
                );
            }
        });
    }

    [Test]
    public void LoadingALayerNamedAfterItsRow_ShowsTheNewRowAfterAMove()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(directory.Path);
        var uri = new Uri(Path.Combine(directory.Path, "legacy.scene"));
        File.WriteAllText(
            uri.LocalPath,
            """
            {
              "Layers": [
                { "ZIndex": 0, "Name": "0", "Color": "Red" },
                { "ZIndex": 1, "Name": "7" },
                { "ZIndex": 2, "Name": "02" },
                { "ZIndex": 12, "Name": "12" },
                { "ZIndex": 3, "Name": "Titles" }
              ]
            }
            """
        );

        Scene scene = CoreSerializer.RestoreFromUri<Scene>(uri);
        using var history = new HistoryHarness(scene);
        using var timeline = CreateViewModel(scene, new LayerMoveService(history.History));
        timeline.Options.Value = timeline.Options.Value with { MaxLayerCount = 4 };

        Assert.That(scene.Layers.Select(layer => layer.Name.Value), Is.EqualTo(new[] { "", "7", "02", "", "Titles" }));
        Assert.That(timeline.LayerHeaders[0].Name.Value, Is.EqualTo("0"));
        timeline.LayerHeaders[0].MoveTo(2, []);
        Assert.That(timeline.LayerHeaders[2].Name.Value, Is.EqualTo("2"));
        Assert.That(timeline.LayerHeaders[2].Color.Value, Is.EqualTo(Avalonia.Media.Colors.Red));
        CoreSerializer.StoreToUri(scene, uri);
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Layers[0].Name.Value, Is.Empty);

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(timeline.LayerHeaders[0].Color.Value, Is.EqualTo(Avalonia.Media.Colors.Red));
        Assert.That(scene.Layers[0].Name.Value, Is.Empty);
        Assert.That(history.History.CanUndo, Is.False);
    }

    private static void AssertHeaderNames(TimelineTabViewModel viewModel, int? namedRow)
    {
        Assert.Multiple(() =>
        {
            for (int row = 0; row < viewModel.LayerHeaders.Count; row++)
            {
                Assert.That(
                    viewModel.LayerHeaders[row].Name.Value,
                    Is.EqualTo(row == namedRow ? "Named" : $"{row}"),
                    $"the name on row {row}"
                );
            }

            Assert.That(
                viewModel.Scene.Layers.Where(layer => layer.Name.Value == "Named").Select(layer => layer.ZIndex.Value),
                namedRow is { } named ? Is.EqualTo(new[] { named }) : Is.Empty,
                "the row of the layer with the name"
            );
        });
    }

    [Test]
    public void LayerTops_follow_height_changes_and_shrink_then_grow()
    {
        using TimelineTabViewModel model = CreateViewModel();
        double rowHeight = model.CalculateLayerTop(1);
        Assert.That(model.CalculateLayerTop(2000), Is.EqualTo(2000 * rowHeight));
        double observed = 0;
        using IDisposable subscription = model.GetTrackedLayerTopObservable(1500).Subscribe(top => observed = top);

        model.LayerHeaders[2].Height.Value += rowHeight;
        Assert.That(observed, Is.EqualTo(1501 * rowHeight));
        Assert.That(model.ToLayerNumber(observed), Is.EqualTo(1499), "The exact edge belongs to the preceding row.");
        Assert.That(model.ToLayerNumber(observed + 1), Is.EqualTo(1500));

        model.Options.Value = model.Options.Value with { MaxLayerCount = 10 };
        Assert.That(model.CalculateLayerTop(2000), Is.EqualTo(2001 * rowHeight));
        model.LayerHeaders[2].Height.Value = rowHeight;
        Assert.That(model.CalculateLayerTop(2000), Is.EqualTo(2000 * rowHeight));
    }

    [Test]
    public void Scrolling_does_not_publish_scale_but_zoom_does()
    {
        using TimelineTabViewModel model = CreateViewModel();
        var values = new List<float>();
        using IDisposable subscription = model.Scale.Subscribe(values.Add);
        model.Options.Value = model.Options.Value with { Offset = new Vector2(500, 800) };
        model.Options.Value = model.Options.Value with { Scale = 0.5f };
        model.Options.Value = model.Options.Value with { Offset = Vector2.Zero };
        Assert.That(values, Is.EqualTo(new[] { 1f, 0.5f }));
    }

    [Test]
    public void PanelWidth_UsesTheViewportWidthAtAnyScale_WithAMinimumOf500Pixels()
    {
        MediaTime end = MediaTime.FromSeconds(30);
        using TimelineTabViewModel model = CreateViewModel(new Scene { Duration = { Value = end } });
        Assert.That(model.PanelWidth.Value, Is.EqualTo(end.TimeToPixel(1) + 500));

        model.ViewportWidth.Value = 1600;
        Assert.That(model.PanelWidth.Value, Is.EqualTo(end.TimeToPixel(1) + 1600));

        model.Options.Value = model.Options.Value with { Scale = TimelineOptions.MaxScale };
        Assert.That(model.PanelWidth.Value, Is.EqualTo(end.TimeToPixel(TimelineOptions.MaxScale) + 1600));

        model.ViewportWidth.Value = 480;
        Assert.That(model.PanelWidth.Value, Is.EqualTo(end.TimeToPixel(TimelineOptions.MaxScale) + 500));
    }

    [Test]
    public void GetViewModelFor_CreatesOneOnFirstUseOnlyForAnElementOfTheScene()
    {
        var scene = new Scene();
        var element = new Element();
        scene.Children.Add(element);
        using TimelineTabViewModel model = CreateViewModel(scene);
        Assert.Multiple(() =>
        {
            Assert.That(model.RealizedElements, Is.Empty);
            Assert.That(model.FindViewModelFor(element), Is.Null);
            Assert.That(model.GetViewModelFor(new Element()), Is.Null);
        });

        ElementViewModel viewModel = model.GetViewModelFor(element)!;
        Assert.Multiple(() =>
        {
            Assert.That(model.GetViewModelFor(element), Is.SameAs(viewModel));
            Assert.That(model.RealizedElements, Is.EqualTo(new[] { viewModel }));
        });

        scene.Children.Remove(element);
        Assert.Multiple(() =>
        {
            Assert.That(model.RealizedElements, Is.Empty);
            Assert.That(model.GetViewModelFor(element), Is.Null);
        });
    }

    [Test]
    public void FindLayerRange_ClampsToTheRowsThatExistWithoutAddingAny()
    {
        using TimelineTabViewModel model = CreateViewModel();
        model.Options.Value = model.Options.Value with { MaxLayerCount = 4 };
        double row = model.LayerHeaders[0].Height.Value;
        Assert.Multiple(() =>
        {
            Assert.That(model.FindLayerRange(-10, row / 2), Is.EqualTo((0, 0)));
            Assert.That(model.FindLayerRange(row * 1.5, row * 2.5), Is.EqualTo((1, 2)));
            Assert.That(model.FindLayerRange(row * 3.5, row * 100), Is.EqualTo((3, 3)));
            Assert.That(model.LayerHeaders, Has.Count.EqualTo(4));
        });
    }

    [Test]
    public void SelectRange_SelectsExactlyTheElementsInRangeOnTheLayers()
    {
        var scene = new Scene();
        var random = new Random(3721);
        for (int i = 0; i < 2000; i++)
        {
            scene.Children.Add(
                new Element
                {
                    Start = { Value = MediaTime.FromSeconds(random.NextDouble() * 100) },
                    Length = { Value = MediaTime.FromSeconds(random.NextDouble() * 3) },
                    ZIndex = { Value = random.Next(10) },
                }
            );
        }

        using TimelineTabViewModel model = CreateViewModel(scene);
        ICoreList<Element> selection = model.EditorContext.GetRequiredService<IEditorSelection>().SelectedElements;
        for (int i = 0; i < 50; i++)
        {
            var range = TimeRange.FromSeconds(random.NextDouble() * 100, random.NextDouble() * 20);
            int first = random.Next(10);
            int last = random.Next(first, 10);

            model.SelectRange(range, first, last);

            Element[] expected =
            [
                .. scene.Children.Where(e =>
                    first <= e.ZIndex.Value && e.ZIndex.Value <= last && range.Intersects(e.Range)
                ),
            ];
            Assert.That(selection, Is.EquivalentTo(expected));
            Assert.That(model.SelectedElements.Select(e => e.Model), Is.EquivalentTo(expected));
        }

        model.SelectRange(TimeRange.FromSeconds(1000, 1), 0, 9);
        Assert.That(selection, Is.Empty);
    }

    [Test]
    public void CalculateLayersBottom_FollowsRowHeightsWithoutAddingRows()
    {
        using TimelineTabViewModel model = CreateViewModel();
        model.Options.Value = model.Options.Value with { MaxLayerCount = 3 };
        double rowHeight = model.LayerHeaders[0].Height.Value;
        Assert.That(model.CalculateLayersBottom(), Is.EqualTo(3 * rowHeight));
        Assert.That(model.LayerHeaders, Has.Count.EqualTo(3));

        model.LayerHeaders[1].Height.Value = rowHeight * 2;
        Assert.That(model.CalculateLayersBottom(), Is.EqualTo(4 * rowHeight));

        model.Options.Value = model.Options.Value with { MaxLayerCount = 1 };
        Assert.That(model.CalculateLayersBottom(), Is.EqualTo(rowHeight));
    }

    // Snapping looks only at the elements near the time, and has to pick what a look at all of them picks, also
    // where two edges are equally near and the one first in the scene wins.
    [Test]
    public void SnapTime_PicksWhatALookAtEveryElementPicks()
    {
        using var harness = new SceneHistoryHarness("beutl_snap");
        Scene scene = harness.Scene;
        var random = new Random(1);
        static MediaTime Frames(int count) => MediaTime.FromSeconds(count / 30.0);
        for (int i = 0; i < 200; i++)
            harness.AddElement(Frames(random.Next(0, 900)), Frames(random.Next(1, 120)), random.Next(0, 5));
        using TimelineTabViewModel viewModel = CreateViewModel(scene);

        void AssertSameAsEveryElement()
        {
            for (int i = 0; i < 500; i++)
            {
                MediaTime time = MediaTime.FromSeconds(random.Next(-30, 2100) / 60.0);
                float scale = random.Next(1, 8) / 4f;
                Element exclude = scene.Children[random.Next(scene.Children.Count)];
                SnapResult expected = SnapHelper.Snap(
                    time,
                    SnapHelper
                        .CollectElementCandidates(scene.Children, exclude)
                        .Concat(
                            SnapHelper.CollectSceneCandidates(
                                scene,
                                viewModel.EditorContext.GetRequiredService<IEditorClock>().CurrentTime.Value
                            )
                        ),
                    viewModel.Options.Value.BpmGrid,
                    scene.GetFrameRate(),
                    scale
                );

                Assert.That(
                    viewModel.SnapTime(time, scale, disabled: false, exclude),
                    Is.EqualTo(expected),
                    $"at {time} with scale {scale}"
                );
            }
        }

        AssertSameAsEveryElement();

        for (int i = 0; i < 50; i++)
            scene.Children[random.Next(scene.Children.Count)].Start.Value = Frames(random.Next(0, 900));
        AssertSameAsEveryElement();

        scene.Children.Move(0, scene.Children.Count - 1);
        scene.Children.RemoveAt(3);
        AssertSameAsEveryElement();
    }

    internal static TimelineTabViewModel CreateViewModel(
        Scene? scene = null,
        ILayerMoveService? layerMoveService = null,
        IElementNudgeService? nudgeService = null,
        IElementGapService? gapService = null,
        ILayerAttributeService? layerAttributeService = null,
        Beutl.Services.INotificationService? notifications = null
    )
    {
        scene ??= new Scene();
        var editorContext = new TestEditorContext(scene, notifications: notifications);
        editorContext.AddService<ITimelineOptionsProvider>(new TestTimelineOptionsProvider(scene));
        editorContext.AddService<IEditorClock>(new TestEditorClock());
        editorContext.AddService<IBufferStatus>(new TestBufferStatus());
        editorContext.AddService<IEditorSelection>(new TestEditorSelection());
        if (layerMoveService is not null)
            editorContext.AddService(layerMoveService);
        if (layerAttributeService is not null)
            editorContext.AddService(layerAttributeService);
        if (nudgeService is not null)
            editorContext.AddService(nudgeService);
        if (gapService is not null)
            editorContext.AddService(gapService);
        return new TimelineTabViewModel(editorContext);
    }

    private sealed class TestTimelineOptionsProvider(Scene scene) : ITimelineOptionsProvider
    {
        public Scene Scene { get; } = scene;

        public IReactiveProperty<TimelineOptions> Options { get; } =
            new ReactiveProperty<TimelineOptions>(new TimelineOptions { MaxLayerCount = 0 });

        public IObservable<float> Scale => Options.Select(x => x.Scale);

        public IObservable<Vector2> Offset => Options.Select(x => x.Offset);
    }

    private sealed class TestEditorClock : IEditorClock
    {
        private readonly ReactivePropertySlim<MediaTime> _currentTime = new(MediaTime.Zero);

        public IReadOnlyReactiveProperty<MediaTime> CurrentTime => _currentTime;

        public IReadOnlyReactiveProperty<MediaTime> MaximumTime { get; } =
            new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(30));

        public void Seek(MediaTime time) => _currentTime.Value = time;
    }

    private sealed class TestEditorSelection : IEditorSelection
    {
        private readonly ReactivePropertySlim<CoreObject?> _selectedObject = new();

        public IReadOnlyReactiveProperty<CoreObject?> SelectedObject => _selectedObject;

        public IReadOnlyReactiveProperty<int?> SelectedLayerNumber { get; } = new ReactivePropertySlim<int?>();

        public ICoreList<Element> SelectedElements { get; } = new CoreList<Element>();

        public void Select(CoreObject? obj, bool notifyIfSelected = false) => _selectedObject.Value = obj;
    }

    private sealed class TestBufferStatus : IBufferStatus
    {
        public IReadOnlyReactiveProperty<double> Start { get; } = new ReactivePropertySlim<double>(0);

        public IReadOnlyReactiveProperty<double> End { get; } = new ReactivePropertySlim<double>(0);

        public IReadOnlyReactiveProperty<CacheBlock[]> CacheBlocks { get; } =
            new ReactivePropertySlim<CacheBlock[]>([]);

        public void UpdateBlocks() { }

        public void ClearCache() { }

        public void LockCache(int startFrame, int endFrame) { }

        public void UnlockCache(int startFrame, int endFrame) { }

        public void DeleteCache(int startFrame, int endFrame) { }

        public long CalculateCacheByteCount(int startFrame, int endFrame)
        {
            return 0;
        }
    }
}
