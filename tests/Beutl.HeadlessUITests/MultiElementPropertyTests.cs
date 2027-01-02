using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Editor.Components.CurvesProperties.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The element property tab edits the selected elements together: it shows a copy of one of them in its usual view, of
// which it shows only what every element holds, and each edit of the copy happens to every element as its own editor
// would make it.
[TestFixture]
public class MultiElementPropertyTests
{
    [AvaloniaTest]
    public async Task DeinterlaceMenuAppliesMixedModesInOneHistoryStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        videos[1].DeinterlaceMode.Value = DeinterlaceMode.On;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var model = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        int before = editor.HistoryManager.UndoCount;

        Assert.That(PropertyEditorHost.TryCreateControl(model, PropertyEditorSurface.Panel, out Control? control), Is.True);
        control!.DataContext = model;
        var window = VideoSourceDeinterlaceMenuTests.CreateWindow(control);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var menu = VideoSourceDeinterlaceMenuTests.DeinterlaceSubmenu(
                VideoSourceDeinterlaceMenuTests.OpenMenu(VideoSourceDeinterlaceMenuTests.MenuButton(control)));
            Assert.That(menu.Items.OfType<FARadioMenuFlyoutItem>().Any(item => item.IsChecked), Is.False);
            Assert.That(menu.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.IsEnabled), Is.All.True);
            VideoSourceDeinterlaceMenuTests.OpenSubmenu(menu);
            VideoSourceDeinterlaceMenuTests.ClickRadio(menu, DeinterlaceMode.Auto);
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value), Is.All.EqualTo(DeinterlaceMode.Auto));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value),
                Is.EqualTo(new[] { DeinterlaceMode.Off, DeinterlaceMode.On }));
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value), Is.All.EqualTo(DeinterlaceMode.Auto));
        }
        finally
        {
            window.Close();
        }
    }

    // #4289: the editors edit the copy, which lies on no timeline, so the lengths used to stay as they were, and the
    // other elements got a source that opened no file.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ChoosingANewVideoMatchesEachElementsLengthInOneUndoStep(bool closeTimeline)
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        if (closeTimeline)
        {
            editor.CloseToolTab(editor.FindToolTab<TimelineTabViewModel>()!);
            HeadlessTestHelpers.Settle();
        }

        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        var decoder = new LengthTestVideoDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            // What the video source editor does once a file is picked. The test video is 37 frames at 25 fps (1.48 s),
            // which is not a whole number of frames at the project's 30 fps.
            source.SetValue(VideoSource.Open(CreateLengthTestVideoFile()));
            int beforeResize = editor.HistoryManager.UndoCount;
            MediaSourceEditorHelper.MatchElementToOriginalDuration(source);
            HeadlessTestHelpers.Settle(4);

            MediaTime expected = MediaTime.FromSeconds(37d / 25)
                .RoundToFrame(new Rational(30), MidpointRounding.ToNegativeInfinity);
            Assert.Multiple(() =>
            {
                // Each element opens the picked file: a copy of the source made from its properties would name no file.
                Assert.That(videos.Select(video => video.Source.Value?.HasUri), Is.All.True);
                Assert.That(videos.Select(video => video.Source.Value!.Uri).Distinct().Count(), Is.EqualTo(1));
                Assert.That(tab.MultipleElements.Value!.ReachedByLastValueEdit, Is.EquivalentTo(elements));
                Assert.That(elements.Select(element => element.Start.Value),
                    Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(1) }));
                Assert.That(elements.Select(element => element.Length.Value), Is.All.EqualTo(expected));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeResize + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.That(elements.Select(element => element.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task VideoTransferInterpretationEditsMixedValuesInOneUndoStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        videos[1].TransferInterpretation.Value = VideoTransferInterpretation.Bt1886;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        int before = editor.HistoryManager.UndoCount;

        Assert.That(source.SelectedTransferInterpretation, Is.Null);
        source.SetTransferInterpretation(VideoTransferInterpretation.Auto);
        HeadlessTestHelpers.Settle();
        Assert.That(videos.Select(video => video.TransferInterpretation.Value), Is.All.EqualTo(VideoTransferInterpretation.Auto));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(videos.Select(video => video.TransferInterpretation.Value), Is.EqualTo(
            new[] { VideoTransferInterpretation.Auto, VideoTransferInterpretation.Bt1886 }));
        source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        Assert.That(source.SelectedTransferInterpretation, Is.Null);

        editor.HistoryManager.Redo();
        HeadlessTestHelpers.Settle();
        source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        Assert.That(source.SelectedTransferInterpretation, Is.EqualTo(VideoTransferInterpretation.Auto));
    }

    [AvaloniaTest]
    public async Task ValueEditsReachEveryElementInOneUndoStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        ((IValueEditorContext<float>)opacity).PreviewEdit(70, new ValueEditRequest { Relative = true });
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 70f, 70f }), "a drag shows on each");
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 80);

        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 80f, 80f }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 40f }));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(100), "the undo shows the element again");
        });

        editor.HistoryManager.Redo();
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 80f, 80f }));
    }

    // The value shown is the first element's, so confirming it, or resetting to it, must still reach the others.
    [AvaloniaTest]
    public async Task ConfirmingTheShownValueWritesTheOthers()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 100);
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 100f }));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

        shapes[1].Opacity.Value = 30;
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        opacity.Reset();
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 100f }));
    }

    // The box of an enum confirms each choice it shows, also one that only follows the playhead.
    [AvaloniaTest]
    public async Task AnEnumThatFollowsThePlayheadIsNotWrittenToTheOthers()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].BlendMode.Value = BlendMode.Multiply;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var blendMode = (EnumEditorViewModel<BlendMode>)Editor(tab, Copy<RectShape>(tab).BlendMode);
        int before = editor.HistoryManager.UndoCount;
        // The list has an order of its own.
        object[] choices = [.. EnumEditorViewModel<BlendMode>.GetItems().Select(item => item.Value)];
        int shown = Array.IndexOf(choices, BlendMode.Multiply);

        ((IValueEditorContext<int>)blendMode).ConfirmEdit(0, shown);
        Assert.That(shapes[1].BlendMode.Value, Is.EqualTo(BlendMode.SrcOver));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));

        ((IValueEditorContext<int>)blendMode).ConfirmEdit(shown, Array.IndexOf(choices, BlendMode.Screen));
        Assert.That(shapes.Select(shape => shape.BlendMode.Value), Is.All.EqualTo(BlendMode.Screen));
    }

    [AvaloniaTest]
    public async Task ObjectsAreAddedHiddenAndRemovedOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var service = (IElementObjectService)editor.GetService(typeof(IElementObjectService))!;
        Element copy = tab.DisplayedElement.Value!;
        int before = editor.HistoryManager.UndoCount;

        service.Add(copy, new EllipseShape());
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.Objects[^1]), Is.All.TypeOf<EllipseShape>());
            Assert.That(elements[0].Objects[^1], Is.Not.SameAs(elements[1].Objects[^1]).And.Not.SameAs(copy.Objects[^1]));
            Assert.That(elements[0].Objects[^1].Id.Value, Is.EqualTo(copy.Objects[^1].Id.Value),
                "the element shown takes exact copies, so it stays equal to the copy");
            Assert.That(elements[1].Objects[^1].Id.Value, Is.Not.EqualTo(copy.Objects[^1].Id.Value));
            Assert.That(elements.Select(element => element.Objects[^1].TimeRange.Value),
                Is.EqualTo(elements.Select(element => element.Range)), "each element puts its own time on the object");
            Assert.That(elements.Select(element => element.Objects[^1].ZIndex.Value),
                Is.EqualTo(elements.Select(element => element.ZIndex.Value)));
            Assert.That(tab.Items, Has.Count.EqualTo(2));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        tab.Items[1].IsEnabled.Value = false;
        Assert.That(elements.Select(element => element.Objects[^1].IsEnabled.Value), Is.All.False);

        service.Remove(copy, copy.Objects[^1]);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.Objects.Count), Is.All.EqualTo(1));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "edits through the copy keep it");
        });
    }

    [AvaloniaTest]
    public async Task EffectsTransformsAndBrushesChangeOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].Fill.Value = new SolidColorBrush(Colors.White);
        shapes[1].Fill.Value = new SolidColorBrush(Colors.Red);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);

        ((FilterEffectGroup)copy.FilterEffect.Value!).Children.Add(new Blur { Sigma = { Value = new Size(5, 5) } });
        ((TranslateTransform)((TransformGroup)copy.Transform.Value!).Children[0]).X.Value = 42;
        editor.HistoryManager.Commit("edit the copy");

        var fill = (BrushEditorViewModel)Editor(tab, copy.Fill);
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(Colors.Blue, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.Green, 1));
        fill.SetValue(fill.Value.Value, gradient);
        ((LinearGradientBrush)copy.Fill.Value!).GradientStops[1].Color.Value = Colors.Yellow;
        editor.HistoryManager.Commit("edit a stop");

        Assert.Multiple(() =>
        {
            foreach (RectShape shape in shapes)
            {
                Assert.That(((FilterEffectGroup)shape.FilterEffect.Value!).Children.Single(), Is.TypeOf<Blur>());
                Assert.That(((Blur)((FilterEffectGroup)shape.FilterEffect.Value!).Children[0]).Sigma.Value, Is.EqualTo(new Size(5, 5)));
                Assert.That(((TranslateTransform)((TransformGroup)shape.Transform.Value!).Children[0]).X.Value, Is.EqualTo(42));
                Assert.That(shape.Fill.Value, Is.TypeOf<LinearGradientBrush>().And.Not.SameAs(copy.Fill.Value));
                Assert.That(((LinearGradientBrush)shape.Fill.Value!).GradientStops.Select(stop => stop.Color.Value),
                    Is.EqualTo(new[] { Colors.Blue, Colors.Yellow }));
            }

            Assert.That(shapes[0].Fill.Value, Is.Not.SameAs(shapes[1].Fill.Value));
        });
    }

    // Adding keyframes runs on each element's own values, at the same time from its start.
    [AvaloniaTest]
    public async Task KeyFramesAreAddedOnEachElementsOwnValues()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        opacity.PrepareToEditAnimation();
        opacity.InsertKeyFrame(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.5, 100f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.5, 40f) }),
                "the second element starts a second later and keeps its own value");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 2));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "the element shown took what the copy did");
        });

        ((IEditorClock)editor.GetService(typeof(IEditorClock))!).Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 60);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.5, 60f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.5, 60f) }),
                "a keyframe's value goes to the keyframe at the same time");
        });

        opacity.RemoveKeyFrame(MediaTime.FromSeconds(0.5));
        Assert.That(shapes.Select(shape => shape.Opacity.GetKeyFrameAnimation()!.KeyFrames.Count), Is.All.EqualTo(1));
        opacity.RemoveAnimation();
        Assert.That(shapes.Select(shape => shape.Opacity.GetKeyFrameAnimation()), Is.All.Null);
    }

    [AvaloniaTest]
    public async Task ExpressionsAndSeparatedComponentsApplyToEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].TransformOrigin.Value = RelativePoint.TopLeft;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);

        var opacity = (NumberEditorViewModel<float>)Editor(tab, copy.Opacity);
        Assert.That(opacity.SetExpression("1 + 2", out string? error), Is.True, error);
        Assert.That(shapes.Select(shape => shape.Opacity.Expression?.ExpressionString), Is.All.EqualTo("1 + 2"));
        opacity.RemoveExpression();
        Assert.That(shapes.Select(shape => shape.Opacity.HasExpression), Is.All.False);

        PropertyEditorViewModel origin = Editor(tab, copy.TransformOrigin);
        origin.SeparateComponents();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.GetPropertyAnimation()), Is.All.InstanceOf<IComponentAnimation>());
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Evaluate(new EvaluationContext(shape.Start))),
                Is.EqualTo(new[] { RelativePoint.Center, RelativePoint.TopLeft }), "each separates its own value");
        });
        origin.UnseparateComponents();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.GetPropertyAnimation()), Is.All.Null);
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Value),
                Is.EqualTo(new[] { RelativePoint.Center, RelativePoint.TopLeft }), "each keeps its own value");
        });
    }

    // The rows of separated components edit those of each element, so a property that only the shown element separates
    // takes no row until every element separates it.
    [AvaloniaTest]
    public async Task APropertyOnlyTheShownElementSeparatesIsLeftOut()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        ComponentAnimations.Separate(shapes[0].TransformOrigin);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        Assert.Multiple(() =>
        {
            Assert.That(HasEditor(tab, Copy<RectShape>(tab).TransformOrigin), Is.False);
            Assert.That(HasEditor(tab, Copy<RectShape>(tab).Opacity), Is.True);
        });

        ComponentAnimations.Separate(shapes[1].TransformOrigin);
        editor.HistoryManager.Commit("separate the other");
        HeadlessTestHelpers.Settle();
        Assert.That(HasEditor(tab, Copy<RectShape>(tab).TransformOrigin), Is.True);
    }

    // A row of two properties runs its commands on the same row of each element.
    [AvaloniaTest]
    public async Task CombinedRowsRunTheirCommandsOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Width.Value = 200;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        PropertyEditorViewModel size = Editor(tab, Copy<RectShape>(tab).Width);
        Assert.That(size, Is.InstanceOf<SizeRow>());
        size.PrepareToEditAnimation();

        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Width), Is.EqualTo(new[] { (0.0, 100f) }));
            Assert.That(KeyFrames(shapes[1].Width), Is.EqualTo(new[] { (0.0, 200f) }));
            Assert.That(shapes.Select(shape => shape.Height.GetKeyFrameAnimation()), Is.All.Not.Null);
        });
    }

    // An edit of some components reaches only those components of each element, as its own editor would take it.
    [AvaloniaTest]
    public async Task EditingSomeComponentsKeepsEachElementsOtherComponents()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Width.Value = 200;
        shapes[1].Height.Value = 50;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        IValueEditorContext<(float, float)> Size()
            => (IValueEditorContext<(float, float)>)Editor(tab, Copy<RectShape>(tab).Width);
        int before = editor.HistoryManager.UndoCount;

        Size().PreviewEdit((130, 100), new ValueEditRequest { EditedComponents = 0b01 });
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (130f, 100f), (130f, 50f) }), "a typed width shows on each");
        Size().ConfirmEdit((100, 100), (130, 100));
        Assert.Multiple(() =>
        {
            Assert.That(Sizes(shapes), Is.EqualTo(new[] { (130f, 100f), (130f, 50f) }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 100f), (200f, 50f) }));

        Size().PreviewEdit((100, 80), new ValueEditRequest { Relative = true, EditedComponents = 0b10 });
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 80f), (200f, 80f) }), "a dragged height shows on each");
        Size().ConfirmEdit((100, 100), (100, 80));
        HeadlessTestHelpers.Settle();

        Size().ConfirmEdit((100, 80), (100, 60));
        HeadlessTestHelpers.Settle();
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 60f), (200f, 60f) }), "a height confirmed without a preview");

        Size().PreviewEdit((100, 100), new ValueEditRequest { EditedComponents = 0b11 });
        Size().ConfirmEdit((100, 60), (100, 100));
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 100f), (100f, 100f) }),
            "a uniform value sets every component, also one the element shown already holds");
    }

    // A point takes its components and its unit on each element's own point.
    [AvaloniaTest]
    public async Task EditingAPointKeepsEachElementsOwnPoint()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].TransformOrigin.Value = new RelativePoint(0.25f, 0.75f, RelativeUnit.Relative);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        PropertyEditorViewModel Origin() => Editor(tab, Copy<RectShape>(tab).TransformOrigin);

        ((IValueEditorContext<RelativePoint>)Origin()).ConfirmEdit(
            RelativePoint.Center, new RelativePoint(0.1f, 0.5f, RelativeUnit.Relative));
        HeadlessTestHelpers.Settle();
        Assert.That(shapes.Select(shape => shape.TransformOrigin.Value), Is.EqualTo(new[]
        {
            new RelativePoint(0.1f, 0.5f, RelativeUnit.Relative), new RelativePoint(0.1f, 0.75f, RelativeUnit.Relative)
        }));

        int before = editor.HistoryManager.UndoCount;
        ((IRelativeUnitEditor)Origin()).SetUnit(RelativeUnit.Absolute);
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Value), Is.EqualTo(new[]
            {
                new RelativePoint(0.1f, 0.5f, RelativeUnit.Absolute), new RelativePoint(0.1f, 0.75f, RelativeUnit.Absolute)
            }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [AvaloniaTest]
    public async Task LockedElementsStayAsTheyAreAndAnEditableOneIsShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        elements[0].IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        MultiElementEditSession session = tab.MultipleElements.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(session.Shown, Is.SameAs(elements[1]));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(40));
            Assert.That(session.LockedNote.Value, Is.EqualTo(string.Format(MessageStrings.MultipleElements_LockedNote, 1)));
            Assert.That(tab.CanEdit.Value, Is.True);
        });

        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        ((IValueEditorContext<float>)opacity).ConfirmEdit(40, 70);
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 70f, 70f }));
    }

    // The note comes in as the selection grows to several elements with a locked one among them, and says what it said until
    // it has gone again.
    [AvaloniaTest]
    public async Task TheNoteMovesTheListAndKeepsItsTextUntilItHasGone()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        elements[1].IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        IEditorSelection selection = Selection(editor);
        selection.Select(elements[0]);
        using var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window { Content = view, Width = 480, Height = 640 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            RevealHost banner = Banner(view);
            // It shares its place with the settings of the scene.
            var list = view.FindControl<DrillDownPanel>("pages")!.GetVisualParent<Panel>()!;
            Assert.That(banner.IsOpen, Is.False);
            using var clock = new FrameClock(window);

            selection.SelectedElements.Add(elements[1]);
            await HeadlessTestHelpers.WaitUntilAsync(() => banner.IsOpen, message: "The note did not show.");
            string note = string.Format(MessageStrings.MultipleElements_LockedNote, 1);
            clock.Advance(FrameClock.Frame * 4);
            double partWay = list.Bounds.Y;
            clock.Advance(UiMotion.Slow);
            double whole = list.Bounds.Y;
            Assert.Multiple(() =>
            {
                Assert.That(partWay, Is.GreaterThan(0).And.LessThan(whole), "The list jumped down.");
                Assert.That(NoteText(view), Is.EqualTo(note));
            });

            selection.SelectedElements.Remove(elements[1]);
            Assert.That(banner.IsOpen, Is.False);
            clock.Advance(FrameClock.Frame * 4);
            Assert.Multiple(() =>
            {
                Assert.That(list.Bounds.Y, Is.GreaterThan(0).And.LessThan(whole), "The list jumped up.");
                Assert.That(NoteText(view), Is.EqualTo(note), "The note went blank before it had gone.");
            });
            clock.Advance(UiMotion.Slow);
            Assert.That(list.Bounds.Y, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    // Only the tab's edits go through the copy, so an edit made elsewhere changes one element and shows again.
    [AvaloniaTest]
    public async Task EditsMadeElsewhereReachOnlyTheirElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;

        shapes[0].Opacity.Value = 10;
        editor.HistoryManager.Commit("edit elsewhere");
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shapes[1].Opacity.Value, Is.EqualTo(100));
            Assert.That(tab.DisplayedElement.Value, Is.Not.SameAs(copy));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(10));
        });
    }

    [AvaloniaTest]
    public async Task TheTabShowsSeveralElementsWhileTheyAreSelectedAndItIsNotPinned()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        Shapes<RectShape>(elements)[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        IEditorSelection selection = Selection(editor);
        selection.Select(elements[0]);
        using var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));

        selection.SelectedElements.Add(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
        Assert.Multiple(() =>
        {
            Assert.That(tab.MultipleElements.Value!.Elements, Is.EqualTo(elements));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(tab.MultipleElements.Value.Copy.Value));
            Assert.That(tab.HasTarget.Value, Is.False, "several elements cannot be pinned");
        });

        // Clicking an element of the selection keeps the selection and shows that element.
        selection.Select(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value?.Shown == elements[1]);
        Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(40));

        selection.SelectedElements.Remove(elements[0]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value, Is.Null, "leaving does not wait");
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]), "the tab shows its element again");

        tab.IsPinned.Value = true;
        selection.SelectedElements.Add(elements[0]);
        await Task.Delay(300);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value, Is.Null, "a pinned tab keeps its element");

        tab.IsPinned.Value = false;
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
    }

    // The copy's rows differ from each element's, so it keeps no view state, and an element shown on its own again gets
    // back the editors it had open.
    [AvaloniaTest]
    public async Task ShowingSeveralElementsLeavesEachElementsViewStateAlone()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new TextBlock(), () => new RectShape());
        var text = (TextBlock)elements[0].Objects[0];
        IEditorSelection selection = Selection(editor);
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        selection.Select(elements[0]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));
        var transform = (TransformEditorViewModel)Editor(tab, text.Transform);
        bool expanded = !transform.IsExpanded.Value;
        transform.IsExpanded.Value = expanded;

        selection.SelectedElements.Add(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
        selection.SelectedElements.Remove(elements[1]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));

        Assert.That(((TransformEditorViewModel)Editor(tab, text.Transform)).IsExpanded.Value, Is.EqualTo(expanded));
    }

    // The tab shows the copy in the view it has for one element. A note above it appears only when an edit leaves an
    // element out.
    [AvaloniaTest]
    public async Task TheViewShowsTheCopyWithANoteOnlyWhenAnEditLeavesAnElementOut()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window { Width = 480, Height = 640, Content = view };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(Banner(view).IsOpen, Is.False, "nothing to note while every element takes the edits");

            EngineObjectPropertyView item = window.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
            ToggleButton visibility = item.FindControl<ToggleButton>("VisibilityButton")!;
            HeadlessTestHelpers.Click(visibility, ticks: 0);
            Assert.That(elements.Select(element => element.IsEnabled.Value), Is.All.False, "Each has no other object.");
            Assert.That(shapes.Select(shape => shape.IsEnabled.Value), Is.All.True);

            elements[2].IsLocked.Value = true;
            editor.HistoryManager.Commit("lock an element");
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(Banner(view).IsOpen, Is.True);
                Assert.That(NoteText(view), Is.EqualTo(string.Format(MessageStrings.MultipleElements_LockedNote, 1)));
            });
        }
        finally { window.Close(); }
    }

    // A text and a shape share what a drawable has, which the tab shows of the text, without what only a text has.
    [AvaloniaTest]
    public async Task OnlyWhatEveryElementHoldsIsShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new TextBlock(), () => new RectShape());
        elements[0].Objects.Add(new SourceSound());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        TextBlock copy = Copy<TextBlock>(tab);

        Assert.Multiple(() =>
        {
            Assert.That(tab.Items.Select(item => item.IsLastShown.Value), Is.EqualTo(new[] { true, false }));
            Assert.That(tab.Items[0].TypeNames, Is.EqualTo(
                $"{TypeDisplayHelpers.GetLocalizedName(typeof(TextBlock))} / {TypeDisplayHelpers.GetLocalizedName(typeof(RectShape))}"));
            Assert.That(HasEditor(tab, copy.Text), Is.False, "only a text has text");
            Assert.That(HasEditor(tab, copy.Size), Is.False);
            Assert.That(HasEditor(tab, copy.Opacity), Is.True, "both are drawn with an opacity");
            Assert.That(HasEditor(tab, copy.Fill), Is.True, "both fill what they draw");
            Assert.That(tab.MultipleElements.Value!.NothingInCommonNote.Value, Is.Null);
        });

        var opacity = (NumberEditorViewModel<float>)Editor(tab, copy.Opacity);
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 30);
        Assert.That(elements.Select(element => ((Drawable)element.Objects[0]).Opacity.Value), Is.All.EqualTo(30f));
    }

    // A shape and a sound share nothing a drawable or a sound has, so the tab says so instead of showing either.
    [AvaloniaTest]
    public async Task ElementsWithNothingInCommonShowANote()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new SourceSound());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        Assert.Multiple(() =>
        {
            Assert.That(tab.Items.Select(item => item.IsShown.Value), Is.All.False);
            Assert.That(tab.MultipleElements.Value!.NothingInCommonNote.Value,
                Is.EqualTo(MessageStrings.MultipleElements_NothingInCommon));
        });
    }

    // Effects are paired by type: the second element's shadow is its first effect, and stands for the copy's second.
    [AvaloniaTest]
    public async Task EffectsArePairedByTypeAndOnlyThoseEveryElementHoldsAreShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow()]);
        Effects(shapes[1]).Children.AddRange([new DropShadow(), new Saturate()]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);
        Element shownCopy = tab.DisplayedElement.Value!;

        Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.EqualTo(new[] { false, true }),
            "the second element has no blur");

        ((DropShadow)Effects(copy).Children[1]).Position.Value = new Point(30, 30);
        editor.HistoryManager.Commit("edit the shadow");
        Assert.That(shapes.Select(shape => Effects(shape).Children.OfType<DropShadow>().Single().Position.Value),
            Is.All.EqualTo(new Point(30, 30)));

        Effects(copy).Children.Add(new InnerShadow());
        editor.HistoryManager.Commit("add an effect");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(DropShadow), typeof(InnerShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(DropShadow), typeof(InnerShadow), typeof(Saturate) }),
                "a new effect goes after the one that stands for its neighbour");
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(shownCopy), "an edit through the copy keeps it");
            Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.EqualTo(new[] { false, true, true }));
        });

        Effects(copy).Children.Move(1, 2);
        editor.HistoryManager.Commit("move the shadow");
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(InnerShadow), typeof(DropShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(InnerShadow), typeof(DropShadow), typeof(Saturate) }));
        });

        Effects(copy).Children.RemoveAt(2);
        editor.HistoryManager.Commit("remove the shadow");
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(InnerShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(InnerShadow), typeof(Saturate) }));
        });
    }

    // Effects of one type pair in the order each element holds them, the first blur with the first blur, whatever lies
    // between them.
    [AvaloniaTest]
    public async Task EffectsInAnotherOrderArePairedByType()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow(), new Blur()]);
        Effects(shapes[1]).Children.AddRange([new DropShadow(), new Blur(), new Blur()]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);
        Size unedited = ((Blur)Effects(shapes[1]).Children[2]).Sigma.Value;

        Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.All.True);

        ((Blur)Effects(copy).Children[0]).Sigma.Value = new Size(7, 7);
        editor.HistoryManager.Commit("edit the first blur");
        Assert.That(Effects(shapes[1]).Children.OfType<Blur>().Select(blur => blur.Sigma.Value),
            Is.EqualTo(new[] { new Size(7, 7), unedited }));
    }

    // An effect added to the copy stands for the one each element takes, even where it goes ahead of an older effect of
    // its type: the rows go on editing the effects they edited.
    [AvaloniaTest]
    public async Task AnEffectAddedAheadOfAnOlderOneOfItsTypeKeepsThePairs()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow()]);
        Effects(shapes[1]).Children.AddRange([new DropShadow(), new Blur { Sigma = { Value = new Size(5, 5) } }]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);
        var older = (Blur)Effects(shapes[1]).Children[1];

        Effects(copy).Children.Add(new Blur());
        editor.HistoryManager.Commit("add a blur");
        Blur added = Effects(shapes[1]).Children.OfType<Blur>().Single(blur => !ReferenceEquals(blur, older));
        Assert.That(Effects(shapes[1]).Children.IndexOf(added), Is.LessThan(Effects(shapes[1]).Children.IndexOf(older)),
            "the new blur goes after the shadow, ahead of the older blur");

        ((Blur)Effects(copy).Children[0]).Sigma.Value = new Size(7, 7);
        ((Blur)Effects(copy).Children[2]).Sigma.Value = new Size(2, 2);
        editor.HistoryManager.Commit("edit both blurs");
        Assert.Multiple(() =>
        {
            Assert.That(older.Sigma.Value, Is.EqualTo(new Size(7, 7)));
            Assert.That(added.Sigma.Value, Is.EqualTo(new Size(2, 2)));
        });
    }

    // Adding an effect where each element holds one effect puts each element's own effect in its new group, as its own
    // editor would, and none in an element that held none.
    [AvaloniaTest]
    public async Task AddingAnEffectKeepsEachElementsOwnEffect()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].FilterEffect.Value = new Blur { Sigma = { Value = new Size(3, 3) } };
        shapes[1].FilterEffect.Value = new Blur { Sigma = { Value = new Size(9, 9) } };
        shapes[2].FilterEffect.Value = null;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        var filter = (FilterEffectEditorViewModel)Editor(tab, Copy<RectShape>(tab).FilterEffect);
        filter.AddItem(new Saturate());
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shapes.Take(2).Select(EffectTypes), Is.All.EqualTo(new[] { typeof(Blur), typeof(Saturate) }));
            Assert.That(shapes.Take(2).Select(shape => ((Blur)Effects(shape).Children[0]).Sigma.Value),
                Is.EqualTo(new[] { new Size(3, 3), new Size(9, 9) }));
            Assert.That(EffectTypes(shapes[2]), Is.EqualTo(new[] { typeof(Saturate) }));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnEffectForCharactersTakesEachTextApart(bool shapeFirst)
    {
        (EditViewModel editor, Element[] elements) = shapeFirst
            ? await OpenElements(() => new RectShape(), () => new TextBlock(), () => new TextBlock())
            : await OpenElements(() => new TextBlock(), () => new TextBlock(), () => new RectShape());
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var copy = (Drawable)tab.DisplayedElement.Value!.Objects[0];
        int before = editor.HistoryManager.UndoCount;

        ((FilterEffectEditorViewModel)Editor(tab, copy.FilterEffect)).AddItem(typeof(DelayAnimationEffect));
        HeadlessTestHelpers.Settle();

        TextBlock[] texts = [.. elements.Select(element => element.Objects[0]).OfType<TextBlock>()];
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => ((FilterEffectGroup)((Drawable)element.Objects[0]).FilterEffect.Value!).Children.Single()),
                Is.All.TypeOf<DelayAnimationEffect>());
            Assert.That(texts.Select(text => text.SplitByCharacters.Value), Is.EqualTo(new[] { true, true }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        Assert.That(texts.Select(text => text.SplitByCharacters.Value), Is.EqualTo(new[] { false, false }));
    }

    [AvaloniaTest]
    public async Task AnEffectForCharactersLeavesATextWithKeyFramesAlone()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new TextBlock(), () => new TextBlock());
        TextBlock[] texts = Shapes<TextBlock>(elements);
        var animation = new KeyFrameAnimation<bool>();
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = false } });
        texts[1].SplitByCharacters.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        ((FilterEffectEditorViewModel)Editor(tab, Copy<TextBlock>(tab).FilterEffect)).AddItem(typeof(RangeAnimatorEffect));
        HeadlessTestHelpers.Settle();

        Assert.That(texts.Select(EffectTypes), Is.All.EqualTo(new[] { typeof(RangeAnimatorEffect) }));
        Assert.That(texts.Select(text => text.SplitByCharacters.Value), Is.EqualTo(new[] { true, false }));
    }

    // A pen holds its dashes as a list of its own: each element keeps a list of its own, and a dash goes in, out or
    // changes at its place in each.
    [AvaloniaTest]
    public async Task DashesStayEachElementsOwnAndChangeAtTheirPlaces()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        foreach (RectShape shape in shapes)
            shape.Pen.Value = new Pen();
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Pen copy = Copy<RectShape>(tab).Pen.Value!;

        copy.DashArray.Value = new Beutl.Collections.CoreList<float>();
        editor.HistoryManager.Commit("give the pen dashes");
        Assert.That(shapes.Select(shape => shape.Pen.Value!.DashArray.Value).Append(copy.DashArray.Value)
            .Distinct<object?>(ReferenceEqualityComparer.Instance).Count(), Is.EqualTo(3), "each holds a list of its own");

        copy.DashArray.Value!.AddRange([2f, 4f]);
        editor.HistoryManager.Commit("add dashes");
        shapes[1].Pen.Value!.DashArray.Value!.Add(6f);
        editor.HistoryManager.Commit("add a dash elsewhere");
        HeadlessTestHelpers.Settle();
        Assert.That(Dashes(shapes[1]), Is.EqualTo(new[] { 2f, 4f, 6f }));

        copy.DashArray.Value![0] = 5f;
        editor.HistoryManager.Commit("change a dash");
        Assert.Multiple(() =>
        {
            Assert.That(Dashes(shapes[0]), Is.EqualTo(new[] { 5f, 4f }));
            Assert.That(Dashes(shapes[1]), Is.EqualTo(new[] { 5f, 4f, 6f }));
        });

        copy.DashArray.Value!.Move(0, 1);
        editor.HistoryManager.Commit("move a dash");
        Assert.Multiple(() =>
        {
            Assert.That(Dashes(shapes[0]), Is.EqualTo(new[] { 4f, 5f }));
            Assert.That(Dashes(shapes[1]), Is.EqualTo(new[] { 4f, 5f, 6f }));
        });

        copy.DashArray.Value!.RemoveAt(0);
        editor.HistoryManager.Commit("remove a dash");
        Assert.Multiple(() =>
        {
            Assert.That(Dashes(shapes[0]), Is.EqualTo(new[] { 5f }));
            Assert.That(Dashes(shapes[1]), Is.EqualTo(new[] { 5f, 6f }));
        });

        static float[] Dashes(RectShape shape) => [.. shape.Pen.Value!.DashArray.Value!];
    }

    // The nodes and connections of a node graph refer to each other by Id and the tab does not show them, so an edit of
    // them stays with the element the copy was made from.
    [AvaloniaTest]
    public async Task NodeGraphEditsStayWithTheShownElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        foreach (RectShape shape in shapes)
            Effects(shape).Children.Add(new NodeGraphFilterEffect());
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        GraphModel copyGraph = Graph(Copy<RectShape>(tab));

        copyGraph.Nodes.Add(new OutputNode());
        editor.HistoryManager.Commit("add a node");

        Assert.Multiple(() =>
        {
            Assert.That(Graph(shapes[0]).Nodes.Select(node => node.Id.Value), Is.EqualTo(copyGraph.Nodes.Select(node => node.Id.Value)),
                "the element shown holds what the copy does");
            Assert.That(Graph(shapes[1]).Nodes, Is.Empty);
        });
    }

    // A layer input keeps its value in its node, so its edit is an edit of the node graph: it reaches the element shown,
    // and the copy keeps showing it rather than showing that element again without it.
    [AvaloniaTest]
    public async Task ALayerInputEditReachesTheShownElementAndStays()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new NodeGraphDrawable(), () => new NodeGraphDrawable());
        var ports = new List<LayerInputNode.LayerInputPort<float>>();
        foreach (Element element in elements)
        {
            var port = new LayerInputNode.LayerInputPort<float>();
            port.SetupProperty("Amount");
            var node = new LayerInputNode();
            node.Items.Add(port);
            ((NodeGraphDrawable)element.Objects[0]).Model.Value!.Nodes.Add(node);
            ports.Add(port);
        }

        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;
        NumberEditorViewModel<float> amount = PropertyEditorTestHost
            .Flatten(tab.Items.Single().Properties, includeGroups: false)
            .OfType<GraphModelEditorViewModel>().Single()
            .NodeMembers.Single().Properties.OfType<NumberEditorViewModel<float>>().Single();

        ((IValueEditorContext<float>)amount).ConfirmEdit(0, 42);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(ports.Select(port => (float)port.Property!.GetValue()!), Is.EqualTo(new[] { 42f, 0f }));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "the copy keeps the edit");
            // A new file picked for such an input takes the length of that one element only.
            Assert.That(tab.MultipleElements.Value!.ReachedByLastValueEdit, Is.EqualTo(new[] { elements[0] }));
        });
    }

    // Changing the type of a transform goes through the editor of an item of a list, which no element has an editor of
    // its own for, so the change of the copy's list reaches each element instead.
    [AvaloniaTest]
    public async Task ChangingTheTypeOfATransformReachesEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var transform = (TransformEditorViewModel)Editor(tab, Copy<RectShape>(tab).Transform);
        transform.IsExpanded.Value = true;
        HeadlessTestHelpers.Settle();
        var first = (TransformEditorViewModel)transform.Group.Value!.Items[0].Context!;

        first.ChangeType(KnownTransformType.Scale);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => ((TransformGroup)shape.Transform.Value!).Children[0]), Is.All.TypeOf<ScaleTransform>());
            Assert.That(transform.Group.Value!.Items[0].IsShown.Value, Is.True, "the row tells of the transform that took its place");
        });
    }

    // Unlocking every element changes nothing the copy holds of them, yet lets the tab edit it.
    [AvaloniaTest]
    public async Task UnlockingTheElementsLetsTheTabEditThem()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        foreach (Element element in elements)
            element.IsLocked.Value = true;
        editor.HistoryManager.Commit("lock the elements");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;
        Assert.That(tab.CanEdit.Value, Is.False);

        foreach (Element element in elements)
            element.IsLocked.Value = false;
        editor.HistoryManager.Commit("unlock the elements");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy));
            Assert.That(tab.CanEdit.Value, Is.True);
        });
    }

    // The copy follows the element it shows to another layer, as it follows its time: the tab keeps the copy rather than
    // copying the element again, and a lock of the layer the element left keeps nothing.
    [AvaloniaTest]
    public async Task TheCopyFollowsTheShownElementToAnotherLayer()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;

        elements[0].ZIndex.Value = 3;
        editor.HistoryManager.Commit("move to another layer");
        HeadlessTestHelpers.Settle();
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        editor.HistoryManager.Commit("lock the layer it left");
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy));
            Assert.That(copy.ZIndex.Value, Is.EqualTo(3));
            Assert.That(tab.CanEdit.Value, Is.True);
        });
    }

    // An expression of the copy reads a property of an element that is not selected, which it finds in the scene.
    [AvaloniaTest]
    public async Task AnExpressionOfTheCopyReadsAnotherElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[2].Opacity.Value = 25;
        shapes[0].Opacity.Expression = Beutl.Engine.Expressions.Expression.Create<float>(
            $"GetProperty<float>(\"{{{shapes[2].Id.Value}}}.Opacity\")");
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, [elements[0], elements[1]]);

        Assert.That(Copy<RectShape>(tab).Opacity.Evaluate(new EvaluationContext(elements[0].Start.Value)), Is.EqualTo(25f));
    }

    // Closing the tab while it shows several elements lets go of the editors it made for the copy.
    [AvaloniaTest]
    public async Task ClosingTheTabDisposesTheEditorsOfTheCopy()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        PropertyEditorViewModel opacity = Editor(tab, Copy<RectShape>(tab).Opacity);

        tab.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(opacity.IsDisposed, Is.True);
            Assert.That(tab.Items, Is.Empty);
        });
    }

    // The copy belongs to no scene, yet its keyframes go on the frames of the project, as the elements' do.
    [AvaloniaTest]
    public async Task KeyFramesOfTheCopyGoOnTheProjectsFrames()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        editor.Scene.FrameRate.Value = new Rational(60);
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);

        opacity.PrepareToEditAnimation();
        opacity.InsertKeyFrame(MediaTime.FromSeconds(1.0 / 60));

        Assert.That(shapes.Select(shape => KeyFrames(shape.Opacity).Select(keyFrame => keyFrame.Seconds)),
            Is.All.EqualTo(new[] { 0, 1.0 / 60 }).Within(1e-9));
    }

    // A locked element is not edited, so what it lacks does not keep the others from editing it.
    [AvaloniaTest]
    public async Task ALockedElementDoesNotHideWhatTheOthersShare()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.Add(new Blur());
        Effects(shapes[2]).Children.Add(new Blur());
        elements[1].IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        Assert.That(EffectList(tab, Copy<RectShape>(tab)).Items.Select(item => item.IsShown.Value), Is.EqualTo(new[] { true }));
    }

    [AvaloniaTest]
    public async Task ValuesThatDifferAreMarkedAndCanBeMadeEqual()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        shapes[0].Fill.Value = new SolidColorBrush(Colors.White);
        shapes[1].Fill.Value = new LinearGradientBrush();
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        PropertyEditorViewModel opacity = Editor(tab, Copy<RectShape>(tab).Opacity);
        PropertyEditorViewModel size = Editor(tab, Copy<RectShape>(tab).Width);
        PropertyEditorViewModel fill = Editor(tab, Copy<RectShape>(tab).Fill);

        Assert.Multiple(() =>
        {
            Assert.That(opacity.ValueDifference.Value, Does.StartWith(MessageStrings.MultipleElements_ValuesDiffer)
                .And.Contain(": 100").And.Contain(": 40"));
            Assert.That(opacity.CanMatchOtherElements, Is.True);
            Assert.That(size.ValueDifference.Value, Is.Null, "both are as wide and as tall");
            Assert.That(fill.ValueDifference.Value, Is.Not.Null, "the brushes are of different types");
            Assert.That(fill.CanMatchOtherElements, Is.False, "the brush editor offers its types to switch to instead");
        });

        opacity.MatchOtherElements();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.All.EqualTo(100f));
            Assert.That(Editor(tab, Copy<RectShape>(tab).Opacity).ValueDifference.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task ACurveThatOnlyAnotherElementAdjustsIsShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        foreach (RectShape shape in shapes) Effects(shape).Children.Add(new Curves());
        ((Curves)Effects(shapes[1]).Children[0]).RedCurve.Value = new CurveMap([new CurveControlPoint(0, 0.1f), new CurveControlPoint(1, 1)]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        var effect = (FilterEffectEditorViewModel)EffectList(tab, Copy<RectShape>(tab)).Items[0].Context!;
        effect.IsExpanded.Value = true;
        HeadlessTestHelpers.Settle();
        CurvesPropertiesViewModel curves = effect.Properties.Value!.Properties.OfType<CurvesPropertiesViewModel>().Single();
        var red = (PropertyEditorViewModel)curves.Adjusted.Single();
        Assert.That(red.HeaderWithoutUnit, Is.EqualTo(GraphicsStrings.Curves_RedCurve));

        red.MatchOtherElements();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((Curves)Effects(shapes[1]).Children[0]).RedCurve.Value, Is.EqualTo(new Curves().RedCurve.Value));
            Assert.That(curves.Adjusted, Is.Empty);
        });
    }

    // Value editors can edit the underlying value below an expression across all selected elements while keeping each
    // element's expression intact; object editors that cannot edit under an expression still leave those elements alone.
    [AvaloniaTest]
    public async Task ValueEditsUnderAnExpressionMirrorAcrossElementsAndDetectUnderlyingDifferences()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].Opacity.Value = 40;
        shapes[1].Opacity.Value = 20;
        shapes[0].Opacity.Expression = Beutl.Engine.Expressions.Expression.Create<float>("Value + 20");
        shapes[1].Opacity.Expression = Beutl.Engine.Expressions.Expression.Create<float>("Value + 20");
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);

        Assert.Multiple(() =>
        {
            Assert.That(opacity.ValueDifference.Value, Does.StartWith(MessageStrings.MultipleElements_ValuesDiffer)
                .And.Contain("40").And.Contain("20"));
        });

        opacity.MatchOtherElements();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.All.EqualTo(40f));
            Assert.That(shapes.Select(shape => shape.Opacity.Expression?.ExpressionString), Is.All.EqualTo("Value + 20"));
            Assert.That(Editor(tab, Copy<RectShape>(tab).Opacity).ValueDifference.Value, Is.Null);
        });

        // Drag preview and confirm apply the mapped underlying value to every element in one undo step.
        opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int beforeDrag = editor.HistoryManager.UndoCount;
        Assert.That(opacity.SetCurrentValueAndGetCoerced(70f), Is.EqualTo(70f));
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.All.EqualTo(50f));
        ((IValueEditorContext<float>)opacity).ConfirmEdit(60f, 70f);
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.All.EqualTo(50f));
            Assert.That(shapes.Select(shape => shape.Opacity.Expression?.ExpressionString), Is.All.EqualTo("Value + 20"));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeDrag + 1));
        });

        editor.HistoryManager.Undo();
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.All.EqualTo(40f));
    }

    // A value goes where each element's own editor would put it: to its keyframe at the playhead, or else to one it adds.
    [AvaloniaTest]
    public async Task ValueEditsGoToTheKeyFrameEachElementEditsAtThePlayhead()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Animate(shapes[0].Opacity, (0, 100), (0.8, 50));
        Animate(shapes[1].Opacity, (0, 40), (0.4, 20));
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);

        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 90);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 90f), (0.8, 50f) }),
                "an editor made with the playhead on the first keyframe edits it");
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 90f), (0.4, 20f) }));
        });

        ((IEditorClock)editor.GetService(typeof(IEditorClock))!).Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Settle();
        opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        ((IValueEditorContext<float>)opacity).ConfirmEdit(80, 60);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 90f), (0.2, 60f), (0.8, 50f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 90f), (0.2, 60f), (0.4, 20f) }),
                "the second element's next keyframe is at another time");
        });
    }

    // Each element's editor adds a keyframe where the edit began, and the edit stays with it though the playhead moves on.
    // An edit that ends with the value it began with gives each element its own value and easing back.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnEditBetweenKeyFramesAddsOneToEachElementUnlessItChangesNothing(bool endsAtStart)
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Animate(shapes[0].Opacity, (0, 100), (0.8, 20));
        Animate(shapes[1].Opacity, (0, 40), (0.4, 20));
        // A new keyframe splits the easing of the one after it, and each element has its own.
        shapes[0].Opacity.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value = new SplineEasing(0.3f, 0.1f, 0.6f, 0.9f);
        shapes[1].Opacity.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value = new SplineEasing(0.7f, 0, 0.8f, 0.5f);
        editor.HistoryManager.Commit("test setup");
        Easing[] easings = Easings();
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        clock.Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Settle();
        int before = editor.HistoryManager.UndoCount;
        var opacity = (IValueEditorContext<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        float start = 0;
        opacity.EditValue.Subscribe(value => start = value).Dispose();

        opacity.PreviewEdit(90, new ValueEditRequest());
        Assert.That(shapes.Select(shape => KeyFrames(shape.Opacity)[1]), Is.All.EqualTo((0.2, 90f)));
        clock.Seek(MediaTime.FromSeconds(0.6));
        HeadlessTestHelpers.Settle();
        float end = endsAtStart ? start : 60;
        opacity.PreviewEdit(end, new ValueEditRequest());
        opacity.ConfirmEdit(start, end);
        HeadlessTestHelpers.Settle();

        if (!endsAtStart)
        {
            Assert.Multiple(() =>
            {
                Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.2, 60f), (0.8, 20f) }));
                Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.2, 60f), (0.4, 20f) }));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
                Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "the element shown took what the copy did");
            });
            editor.HistoryManager.Undo();
        }

        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.8, 20f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.4, 20f) }));
            Assert.That(Easings(), Is.EqualTo(easings));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
        });

        Easing[] Easings() => [.. shapes.SelectMany(shape => shape.Opacity.GetKeyFrameAnimation()!.KeyFrames)
            .Select(keyFrame => keyFrame.Easing.Value)];
    }

    // An edit that only the copy runs, as one in the graph editor opened on it, repeats a new keyframe on each element. One
    // that an element already has at that time stands for it.
    [AvaloniaTest]
    public async Task AKeyFrameAddedToTheCopyJoinsAnElementsOwnAtItsTime()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Animate(shapes[0].Opacity, (0, 100), (0.8, 20));
        Animate(shapes[1].Opacity, (0, 40), (0.4, 20));
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var added = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.4) }, Value = { Value = 60 } };

        Copy<RectShape>(tab).Opacity.GetKeyFrameAnimation()!.KeyFrames.Insert(1, added);
        Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.4, 20f) }));
        added.Value.Value = 50;

        Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.4, 50f), (0.8, 20f) }));
        Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.4, 50f) }));
    }

    // The swatch of a brush edits the color of each element's brush where that element's keyframes are.
    [AvaloniaTest]
    public async Task ABrushColorBetweenKeyFramesAddsOneToEachElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(CreateShape, CreateShape);
        RectShape[] shapes = Shapes<RectShape>(elements);
        Color(shapes[1]).GetKeyFrameAnimation()!.KeyFrames[1].KeyTime.Value = MediaTime.FromSeconds(0.4);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        ((IEditorClock)editor.GetService(typeof(IEditorClock))!).Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Settle();
        int before = editor.HistoryManager.UndoCount;

        ((BrushEditorViewModel)Editor(tab, Copy<RectShape>(tab).Fill)).SetColor(Colors.White, Colors.Lime);

        Assert.Multiple(() =>
        {
            Assert.That(Keys(shapes[0]), Is.EqualTo(new[] { (0.0, Colors.Red), (0.2, Colors.Lime), (0.8, Colors.Blue) }));
            Assert.That(Keys(shapes[1]), Is.EqualTo(new[] { (0.0, Colors.Red), (0.2, Colors.Lime), (0.4, Colors.Blue) }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        static RectShape CreateShape()
        {
            var brush = new SolidColorBrush();
            brush.Color.SetKeyFrameAnimation(new KeyFrameAnimation<Color>
            {
                KeyFrames =
                {
                    new KeyFrame<Color> { Value = { Value = Colors.Red } },
                    new KeyFrame<Color> { KeyTime = { Value = MediaTime.FromSeconds(0.8) }, Value = { Value = Colors.Blue } }
                }
            });
            return new RectShape { Fill = { Value = brush } };
        }

        static IProperty<Color> Color(RectShape shape) => ((SolidColorBrush)shape.Fill.Value!).Color;

        static (double, Color)[] Keys(RectShape shape) => [.. Color(shape).GetKeyFrameAnimation()!.KeyFrames
            .Select(keyFrame => (keyFrame.KeyTime.Value.ToSeconds(), ((KeyFrame<Color>)keyFrame).Value.Value))];
    }

    // A color that the brush of one of the elements follows is another element's, which the edit leaves alone.
    [AvaloniaTest]
    public async Task ABrushColorEditLeavesTheColorThatAnElementFollowsAlone()
    {
        var source = new SolidColorBrush(Colors.Blue);
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } },
            () => new RectShape
            {
                Fill =
                {
                    Value = new SolidColorBrush
                    {
                        Color =
                        {
                            Expression = new Beutl.Engine.Expressions.ReferenceExpression<Color>(
                                source.Id.Value, nameof(SolidColorBrush.Color))
                        }
                    }
                }
            });
        await TestShell.AddElementAsync(
            editor, () => new RectShape { Fill = { Value = source } }, MediaTime.Zero, MediaTime.FromSeconds(10), 5);
        editor.HistoryManager.Commit("test setup");
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        ((BrushEditorViewModel)Editor(tab, Copy<RectShape>(tab).Fill)).SetColor(Colors.Red, Colors.Lime);

        Assert.That(((SolidColorBrush)shapes[0].Fill.Value!).Color.Value, Is.EqualTo(Colors.Lime));
        Assert.That(source.Color.Value, Is.EqualTo(Colors.Blue));
        Assert.That(((SolidColorBrush)shapes[1].Fill.Value!).Color.Evaluate(new EvaluationContext(MediaTime.FromSeconds(1))),
            Is.EqualTo(Colors.Blue));
    }

    // The values are compared as each element's editor would show them, not by the keyframes that make them.
    [AvaloniaTest]
    public async Task ValuesAreComparedAsTheKeyFramesMakeThemAtThePlayhead()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Animate(shapes[0].Opacity, (0, 0), (0.4, 40));
        Animate(shapes[1].Opacity, (0, 20), (0.8, 20));
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        PropertyEditorViewModel opacity = Editor(tab, Copy<RectShape>(tab).Opacity);
        Assert.That(opacity.ValueDifference.Value, Does.Contain(": 0").And.Contain(": 20"));

        clock.Seek(MediaTime.FromSeconds(0.2));
        await HeadlessTestHelpers.WaitUntilAsync(() => opacity.ValueDifference.Value == null,
            message: "Both elements show 20 there.");
        clock.Seek(MediaTime.FromSeconds(0.3));
        await HeadlessTestHelpers.WaitUntilAsync(() => opacity.ValueDifference.Value?.Contains(": 30") == true,
            message: "The first element shows 30 there.");
    }

    // Each element's own clock places the playhead for it: keyframes on the scene's clock are at the playhead itself,
    // the others as far into the element as into the one shown, whichever clock the element shown uses.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ValueEditsFollowEachElementsOwnClock(bool shownOnSceneClock)
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Animate(shapes[0].Opacity, (0, 100), (0.2, 90), (0.8, 50));
        if (shownOnSceneClock)
            Animate(shapes[1].Opacity, (0, 40), (0.2, 20));
        else
            Animate(shapes[1].Opacity, (0.2, 40), (1.2, 20));
        shapes[0].Opacity.GetKeyFrameAnimation()!.UseGlobalClock.Value = shownOnSceneClock;
        shapes[1].Opacity.GetKeyFrameAnimation()!.UseGlobalClock.Value = !shownOnSceneClock;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        ((IEditorClock)editor.GetService(typeof(IEditorClock))!).Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Settle();
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        await HeadlessTestHelpers.WaitUntilAsync(() => opacity.ValueDifference.Value?.Contains(": 90") == true,
            message: "The values are compared again at the playhead.");
        Assert.That(opacity.ValueDifference.Value, Does.Contain(shownOnSceneClock ? ": 20" : ": 40"),
            "the other element's value is read at its own playhead");

        ((IValueEditorContext<float>)opacity).ConfirmEdit(90, 60);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.2, 60f), (0.8, 50f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(shownOnSceneClock
                ? new[] { (0.0, 40f), (0.2, 60f) }
                : new[] { (0.2, 60f), (1.2, 20f) }));
        });
    }

    [AvaloniaTest]
    public async Task TheMenuMarksAValueThatDiffers()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        Shapes<RectShape>(elements)[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        PropertyEditorViewModel opacity = Editor(tab, Copy<RectShape>(tab).Opacity);
        PropertyEditorViewModel size = Editor(tab, Copy<RectShape>(tab).Width);
        Beutl.Editor.Components.PropertyEditors.ViewModels.PropertyPair.Find(Copy<RectShape>(tab).Width)!.SetKeepsSeparated(false);
        HeadlessTestHelpers.Settle();
        var window = new Window { Width = 480, Height = 900, Content = new ElementPropertyTabView { DataContext = tab } };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(Badge(window, opacity).IsVisible, Is.True);
                Assert.That(ToolTip.GetTip(Badge(window, opacity).FindAncestorOfType<Button>()!),
                    Is.EqualTo(opacity.ValueDifference.Value));
                Assert.That(Badge(window, size).IsVisible, Is.False);
                Assert.That(Menu(window, opacity).FindMenuItem("editInlineAnimationItem")!.IsVisible, Is.False,
                    "the copy has no track on the timeline to show it inline");
            });
        }
        finally { window.Close(); }
    }

    // An effect that another element lacks takes no row in the view, whichever editor lists the effects.
    [AvaloniaTest]
    public async Task TheViewLeavesOutAnEffectAnotherElementLacks()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow()]);
        Effects(shapes[1]).Children.Add(new DropShadow());
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var filter = (FilterEffectEditorViewModel)Editor(tab, Copy<RectShape>(tab).FilterEffect);
        filter.IsExpanded.Value = true;
        var window = new Window { Width = 480, Height = 900, Content = new ElementPropertyTabView { DataContext = tab } };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListItemEditor[] rows = [.. window.GetVisualDescendants().OfType<ListItemEditor>()
                .Where(row => row.DataContext is ListItemEditorViewModel<FilterEffect>)];
            Assert.That(rows.Select(row => (((ListItemEditorViewModel<FilterEffect>)row.DataContext!).ItemAccessor.GetValue()?.GetType(), row.IsVisible)),
                Is.EqualTo(new[] { (typeof(Blur), false), (typeof(DropShadow), true) }));
        }
        finally { window.Close(); }
    }

    private const string LengthTestVideoExtension = ".multi-element-length-video";

    private static string CreateLengthTestVideoFile()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"replacement-{Guid.NewGuid():N}{LengthTestVideoExtension}");
        File.WriteAllBytes(path, []);
        return path;
    }

    private sealed class LengthTestVideoDecoder : IDecoderInfo
    {
        public string Name => "Multi-element length test decoder";
        public IEnumerable<string> VideoExtensions() => [LengthTestVideoExtension];
        public IEnumerable<string> AudioExtensions() => [];
        public MediaReader? Open(string file, MediaOptions options)
            => Path.GetExtension(file) == LengthTestVideoExtension ? new LengthTestVideoReader() : null;
    }

    private sealed class LengthTestVideoReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } = new("test", 37, new PixelSize(16, 16), new Rational(25, 1));
        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();
        public override bool HasVideo => true;
        public override bool HasAudio => false;
        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image) { image = null; return false; }
        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound) { sound = null; return false; }
    }

    private static async Task<(EditViewModel Editor, Element[] Elements)> OpenElements(params Func<EngineObject>[] creates)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("multiple-elements");
        for (int i = 0; i < creates.Length; i++)
        {
            await TestShell.AddElementAsync(editor, creates[i], MediaTime.FromSeconds(i), MediaTime.FromSeconds(1), i);
        }

        return (editor, [.. scene.Children.OrderBy(element => element.Start.Value)]);
    }

    // A tab showing the elements, the first of them selected last.
    private static ElementPropertyTabViewModel OpenTab(EditViewModel editor, Element[] elements)
    {
        IEditorSelection selection = Selection(editor);
        selection.Select(elements[0]);
        foreach (Element element in elements.Skip(1))
        {
            selection.SelectedElements.Add(element);
        }

        var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value?.Elements, Is.EqualTo(elements));
        return tab;
    }

    private static IEditorSelection Selection(EditViewModel editor)
        => (IEditorSelection)editor.GetService(typeof(IEditorSelection))!;

    private static T[] Shapes<T>(Element[] elements) => [.. elements.Select(element => (T)(object)element.Objects[0])];

    private static T Copy<T>(ElementPropertyTabViewModel tab) => (T)(object)tab.DisplayedElement.Value!.Objects[0];

    // The editor of the copy's property among the tab's rows.
    private static PropertyEditorViewModel Editor(ElementPropertyTabViewModel tab, IProperty property)
        => PropertyEditorTestHost.Flatten(tab.Items.SelectMany(item => item.Properties), includeGroups: false)
            .OfType<PropertyEditorViewModel>()
            .First(editor => editor.EditedProperties.Any(adapter => ReferenceEquals(adapter.GetEngineProperty(), property)));

    // What an editor knows to stand for its object also counts for what that one holds, and for no other editor.
    [Test]
    public void GivenCounterpartsReachWhatTheirObjectHolds()
    {
        RectShape[] shapes = [.. Enumerable.Range(0, 3).Select(_ => new RectShape())];
        KeyFrameAnimation<float>[] animations = [.. shapes.Select(shape => new KeyFrameAnimation<float>())];
        foreach ((RectShape shape, KeyFrameAnimation<float> animation) in shapes.Zip(animations))
            shape.Width.SetKeyFrameAnimation(animation);
        var other = new Element { Objects = { shapes[1] } };
        var correspondence = new MultiElementCorrespondence(new Element { Objects = { shapes[0] } });
        var given = new MultiElementCounterparts(shapes[0], _ => shapes[2]);

        foreach (int turn in Enumerable.Range(0, 2))
        {
            Assert.That(Found(null), Is.EqualTo((shapes[1], animations[1])), $"{turn}");
            Assert.That(Found(given), Is.EqualTo((shapes[2], animations[2])), $"{turn}");
        }

        (CoreObject?, CoreObject?) Found(MultiElementCounterparts? counterparts)
            => (correspondence.Find(shapes[0], other, counterparts), correspondence.Find(animations[0], other, counterparts));
    }

    [Test]
    public void CopyValue_clones_a_spring_easing_so_replicated_elements_do_not_share_it()
    {
        var shown = new Element();
        using var replicator = new MultiElementReplicator(
            new MultiElementCorrespondence(shown), shown, [], _ => true, null);
        var spring = new SpringEasing(2f, 250f, 3f, -1f);

        var copy = (SpringEasing)replicator.CopyValue(spring, exact: true)!;
        spring.Mass = 9f;

        Assert.Multiple(() =>
        {
            Assert.That(copy, Is.Not.SameAs(spring));
            Assert.That(copy.Mass, Is.EqualTo(2f));
            Assert.That(copy.Stiffness, Is.EqualTo(250f));
        });
    }

    private static bool HasEditor(ElementPropertyTabViewModel tab, IProperty property)
        => PropertyEditorTestHost.Flatten(tab.Items.SelectMany(item => item.Properties), includeGroups: false)
            .OfType<PropertyEditorViewModel>()
            .Any(editor => editor.EditedProperties.Any(adapter => ReferenceEquals(adapter.GetEngineProperty(), property)));

    private static FilterEffectGroup Effects(Drawable drawable) => (FilterEffectGroup)drawable.FilterEffect.Value!;

    private static Type[] EffectTypes(Drawable drawable) => [.. Effects(drawable).Children.Select(effect => effect.GetType())];

    private static GraphModel Graph(Drawable drawable)
        => ((NodeGraphFilterEffect)Effects(drawable).Children.Single()).Model.Value!;

    // The editor of the copy's effects, opened as the view opens it.
    private static ListEditorViewModel<FilterEffect> EffectList(ElementPropertyTabViewModel tab, Drawable copy)
    {
        var filter = (FilterEffectEditorViewModel)Editor(tab, copy.FilterEffect);
        filter.IsExpanded.Value = true;
        HeadlessTestHelpers.Settle();
        return filter.Group.Value!;
    }

    private static void Animate(IProperty<float> property, params (double Seconds, float Value)[] keyFrames)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double seconds, float value) in keyFrames)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(seconds) },
                Value = { Value = value }
            });
        }

        property.SetKeyFrameAnimation(animation);
    }

    // The bar above the properties that notes what an edit of several elements leaves out.
    private static RevealHost Banner(ElementPropertyTabView view)
        => view.FindControl<RevealHost>("multipleElementsBanner")!;

    private static string? NoteText(ElementPropertyTabView view)
        => view.FindControl<Avalonia.Controls.TextBlock>("editNoteText")!.Text;

    // The mark of differing values on the menu of editor's row.
    private static Avalonia.Controls.Shapes.Ellipse Badge(Window window, PropertyEditorViewModel editor)
        => Menu(window, editor).GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
            .Single(ellipse => ellipse.Name == "valueDifferenceBadge");

    private static PropertyEditorMenu Menu(Window window, PropertyEditorViewModel editor)
        => window.GetVisualDescendants().OfType<PropertyEditorMenu>().Single(menu => ReferenceEquals(menu.DataContext, editor));

    private static (float Width, float Height)[] Sizes(RectShape[] shapes)
        => [.. shapes.Select(shape => (shape.Width.Value, shape.Height.Value))];

    private static (double Seconds, float Value)[] KeyFrames(IProperty<float> property)
        => property.GetKeyFrameAnimation() is { } animation
            ? [.. animation.KeyFrames.Select(keyFrame => (keyFrame.KeyTime.Value.ToSeconds(), (float)keyFrame.Value!))]
            : [];
}
