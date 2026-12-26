using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Moq;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class GraphEditorEditingTests
{
    [Test]
    public void Speed_graph_uses_units_per_second_and_ease_derivative()
    {
        var ease = new SplineEasing(1f / 3, 0, 2f / 3, 1);
        Assert.Multiple(() =>
        {
            Assert.That(GraphEditorCurveMath.Velocity(new LinearEasing(), 0.5, 100, 2), Is.EqualTo(50));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0, 100, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 100, 2), Is.EqualTo(75).Within(0.001));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 1, 100, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, -100, 2), Is.EqualTo(-75).Within(0.001));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 0, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 100, 0), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(new HoldEasing(), 1, 100, 2), Is.Zero);
        });
    }

    [AvaloniaTest]
    [TestCase("active")]
    [TestCase("switch")]
    [TestCase("switch-back")]
    [TestCase("detach")]
    [TestCase("reattach")]
    [TestCase("close")]
    [TestCase("dispose")]
    [TestCase("channel")]
    [TestCase("channel-back")]
    [TestCase("value")]
    [TestCase("value-back")]
    [TestCase("time")]
    [TestCase("easing")]
    [TestCase("tangent")]
    [TestCase("spring")]
    [TestCase("selection")]
    [TestCase("selection-back")]
    [TestCase("failure")]
    public async Task Pending_cut_only_deletes_from_the_original_active_graph(string change)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var otherAnimation = new KeyFrameAnimation<float>();
        otherAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 50 } });
        using var otherModel = new GraphEditorViewModel(graph.Model.EditorContext, otherAnimation, graph.Model.Element);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        IAsyncDataTransfer? data = null;
        clipboard
            .Setup(x => x.SetDataAsync(It.IsAny<IAsyncDataTransfer?>()))
            .Callback<IAsyncDataTransfer?>(value => data = value)
            .Returns(completed.Task);
        int undo = graph.Model.HistoryManager.UndoCount;
        if (change == "spring")
        {
            graph.Second.Easing.Value = new SpringEasing(1f, 100f, 10f, 0f);
            graph.Model.HistoryManager.Commit();
            undo = graph.Model.HistoryManager.UndoCount;
        }
        try
        {
            Task cut = graph.View.CutSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object));
            Assert.That(cut.IsCompleted, Is.False);
            Assert.That(data, Is.Not.Null);
            Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
            switch (change)
            {
                case "switch":
                    graph.View.DataContext = otherModel;
                    break;
                case "switch-back":
                    graph.View.DataContext = otherModel;
                    graph.View.DataContext = graph.Model;
                    break;
                case "detach":
                    graph.Window.Content = null;
                    break;
                case "reattach":
                    graph.Window.Content = null;
                    graph.Window.Content = graph.View;
                    break;
                case "close":
                    graph.Window.Close();
                    break;
                case "dispose":
                    graph.Model.Dispose();
                    break;
                case "channel":
                    graph.Model.SelectedView.Value = null;
                    break;
                case "channel-back":
                    var channel = graph.Model.SelectedView.Value;
                    graph.Model.SelectedView.Value = null;
                    graph.Model.SelectedView.Value = channel;
                    break;
                case "value":
                    graph.First.Value.Value = 120;
                    break;
                case "value-back":
                    graph.First.Value.Value = 120;
                    graph.First.Value.Value = 100;
                    break;
                case "time":
                    graph.First.KeyTime.Value = MediaTime.FromSeconds(0.7);
                    break;
                case "easing":
                    graph.Second.Easing.Value = new CubicEaseIn();
                    break;
                case "tangent":
                    ((SplineEasing)graph.Second.Easing.Value).Y1 = 0.1f;
                    break;
                case "spring":
                    ((SpringEasing)graph.Second.Easing.Value).Mass = 2f;
                    break;
                case "selection":
                    graph.Model.SelectedView.Value!.SetSelection([graph.First]);
                    break;
                case "selection-back":
                    graph.Model.SelectedView.Value!.SetSelection([]);
                    graph.Model.SelectedView.Value.SetSelection([graph.First, graph.Second]);
                    break;
            }
            string beforeCompletion = GraphScope.Snapshot(graph.Animation);
            if (change == "failure")
                completed.SetException(new IOException("Clipboard write failed."));
            else
                completed.SetResult();
            await cut;
            Assert.That(otherAnimation.KeyFrames, Has.Count.EqualTo(1));
            Assert.That(graph.Animation.KeyFrames.Count, Is.EqualTo(change == "active" ? 0 : 2));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (change == "active" ? 1 : 0)));
            if (change != "active")
                Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(beforeCompletion));
            if (change == "active")
            {
                graph.Model.HistoryManager.Undo();
                Assert.That(graph.Animation.KeyFrames, Is.EqualTo(new[] { graph.First, graph.Second }));
            }
        }
        finally
        {
            data?.Dispose();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pending_cut_cancels_when_switching_color_channels_and_back(bool navigate)
    {
        using var graph = await GraphScope.CreateAsync();
        var animation = new KeyFrameAnimation<Beutl.Media.Color>();
        animation.KeyFrames.Add(
            new KeyFrame<Beutl.Media.Color> { Value = { Value = Beutl.Media.Color.FromArgb(255, 10, 20, 30) } }
        );
        animation.KeyFrames.Add(
            new KeyFrame<Beutl.Media.Color>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = Beutl.Media.Color.FromArgb(255, 30, 40, 50) },
            }
        );
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var brush = new Beutl.Media.SolidColorBrush();
        brush.Color.SetKeyFrameAnimation(animation);
        shape.Fill.Value = brush;
        graph.Model.HistoryManager.Commit();
        using var model = new GraphEditorViewModel(graph.Model.EditorContext, animation, graph.Model.Element);
        graph.View.DataContext = model;
        var firstChannel = model.Views[0];
        firstChannel.SetSelection(animation.KeyFrames);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        IAsyncDataTransfer? data = null;
        clipboard
            .Setup(x => x.SetDataAsync(It.IsAny<IAsyncDataTransfer?>()))
            .Callback<IAsyncDataTransfer?>(value => data = value)
            .Returns(completed.Task);
        int undo = model.HistoryManager.UndoCount;
        try
        {
            Task cut = graph.View.CutSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object));
            Assert.That(cut.IsCompleted, Is.False);
            if (navigate)
            {
                model.SelectedView.Value = model.Views[1];
                model.SelectedView.Value = firstChannel;
            }
            completed.SetResult();
            await cut;
            Assert.That(animation.KeyFrames.Count, Is.EqualTo(navigate ? 2 : 0));
            Assert.That(model.HistoryManager.UndoCount, Is.EqualTo(undo + (navigate ? 0 : 1)));
        }
        finally
        {
            data?.Dispose();
            graph.View.DataContext = null;
        }
    }

    [AvaloniaTest]
    [Combinatorial]
    public async Task Pending_graph_paste_requires_the_same_active_context(
        [Values(
            "active",
            "switch",
            "switch-back",
            "detach",
            "reattach",
            "close",
            "dispose",
            "channel-back",
            "selection-back"
        )]
            string change,
        [Values("selection", "key", "background")] string entry
    )
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var otherAnimation = new KeyFrameAnimation<float>();
        otherAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 50 } });
        using var other = new GraphEditorViewModel(graph.Model.EditorContext, otherAnimation, graph.Model.Element);
        var clipboard = new Mock<IClipboard>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.Setup(x => x.TryGetDataAsync()).Returns(Read);
        graph.Model.Seek(MediaTime.FromSeconds(3));
        string before = GraphScope.Snapshot(graph.Animation);
        int undo = graph.Model.HistoryManager.UndoCount;
        Task paste = entry switch
        {
            "key" => ((GraphEditorKeyFrameViewModel)graph.KeyFrame(graph.Second).DataContext!).PasteAsync(
                new AvaloniaClipboardGateway(clipboard.Object)
            ),
            "background" => graph.Model.PasteKeyFrameAtPositionAsync(
                MediaTime.FromSeconds(3),
                new AvaloniaClipboardGateway(clipboard.Object)
            ),
            _ => graph.Model.PasteSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object)),
        };
        Assert.That(paste.IsCompleted, Is.False);
        switch (change)
        {
            case "switch":
                graph.View.DataContext = other;
                break;
            case "switch-back":
                graph.View.DataContext = other;
                graph.View.DataContext = graph.Model;
                break;
            case "detach":
                graph.Window.Content = null;
                break;
            case "reattach":
                graph.Window.Content = null;
                graph.Window.Content = graph.View;
                break;
            case "close":
                graph.Window.Close();
                break;
            case "dispose":
                graph.Model.Dispose();
                break;
            case "channel-back":
                var channel = graph.Model.SelectedView.Value;
                graph.Model.SelectedView.Value = null;
                graph.Model.SelectedView.Value = channel;
                break;
            case "selection-back":
                graph.Model.SelectedView.Value!.SetSelection([]);
                graph.Model.SelectedView.Value.SetSelection(graph.Animation.KeyFrames);
                break;
        }
        gate.SetResult();
        await paste;
        Assert.That(otherAnimation.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(otherAnimation.KeyFrames[0].Value, Is.EqualTo(50));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (change == "active" ? 1 : 0)));
        if (change == "active")
            graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));

        async Task<IAsyncDataTransfer?> Read()
        {
            await gate.Task;
            return CreatePasteData(entry == "key" ? "key" : "selection");
        }
    }

    internal static IAsyncDataTransfer CreatePasteData(string format)
    {
        var key = new KeyFrame<float> { Value = { Value = 77 }, KeyTime = { Value = MediaTime.FromSeconds(1) } };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(key);
        ICoreSerializable value = format == "key" ? key : animation;
        string json = GraphScope.Snapshot(value);
        var data = new DataTransfer();
        data.Add(
            DataTransferItem.Create(
                format switch
                {
                    "key" => BeutlDataFormats.KeyFrame,
                    "animation" => BeutlDataFormats.KeyFrameAnimation,
                    _ => BeutlDataFormats.KeyFrameSelection,
                },
                json
            )
        );
        return data;
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None)]
    [TestCase(RawInputModifiers.Alt)]
    public async Task Cut_keyboard_shortcut_copies_and_deletes_with_one_undo(RawInputModifiers extra)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.View.Focus();
        int undo = graph.Model.HistoryManager.UndoCount;
        var modifier = (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | extra;
        graph.Window.KeyPress(Key.X, modifier, PhysicalKey.X, null);
        graph.Window.KeyRelease(Key.X, modifier, PhysicalKey.X, null);
        await HeadlessTestHelpers.WaitUntilAsync(() => graph.Animation.KeyFrames.Count == 0);
        Assert.That(await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection), Is.Not.Null);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    [TestCase(false, true, false, true)]
    [TestCase(false, true, true, true)]
    [TestCase(true, true, false, true)]
    [TestCase(true, true, true, true)]
    public async Task Graph_selection_pastes_into_timeline_without_replacing_other_keys(
        bool globalClock,
        bool occupied,
        bool locked,
        bool keyMenu = false
    )
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        Assert.That(
            await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!)),
            Is.True
        );
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var target = new KeyFrameAnimation<float> { UseGlobalClock = { Value = globalClock } };
        target.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 20 } });
        double start = globalClock ? 5 : 3;
        if (occupied)
            target.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(start) }, Value = { Value = 900 } }
            );
        shape.Height.SetKeyFrameAnimation(target);
        graph.Model.Element.Start.Value = MediaTime.FromSeconds(2);
        graph.Model.Element.IsLocked.Value = locked;
        graph.Model.HistoryManager.Commit();
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        using var inline = new InlineAnimationLayerViewModel(property, timeline, timeline.AllElements().Single());
        string before = GraphScope.Snapshot(target);
        int undo = graph.Model.HistoryManager.UndoCount;
        if (keyMenu)
            await inline
                .Items.Single(item => item.Model.KeyTime.Value.ToSeconds() == start)
                .PasteAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        else
            await inline.PasteKeyFrameAtPositionAsync(
                MediaTime.FromSeconds(5),
                new AvaloniaClipboardGateway(graph.Window.Clipboard!)
            );
        if (locked)
        {
            Assert.That(GraphScope.Snapshot(target), Is.EqualTo(before));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            return;
        }
        Assert.That(
            target.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()),
            Is.EqualTo(new[] { 0, start, start + 1 })
        );
        Assert.That(target.KeyFrames.Select(key => key.Value), Is.EqualTo(new[] { 20f, 100f, 500f }));
        Assert.That(target.UseGlobalClock.Value, Is.EqualTo(globalClock));
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(inline.Items, Has.Count.EqualTo(3));
        Assert.That(inline.Width.Value, Is.EqualTo(target.Duration.TimeToPixel(timeline.Options.Value.Scale)));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(target), Is.EqualTo(before));
        Assert.That(inline.Width.Value, Is.EqualTo(target.Duration.TimeToPixel(timeline.Options.Value.Scale)));
        graph.Model.HistoryManager.Redo();
        Assert.That(target.KeyFrames, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase("lock")]
    [TestCase("replace")]
    [TestCase("dispose")]
    public async Task Pending_timeline_selection_paste_rechecks_the_destination(string change)
    {
        using var graph = await GraphScope.CreateAsync();
        await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        string json = (await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection))!;
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var target = new KeyFrameAnimation<float>();
        target.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 20 } });
        shape.Height.SetKeyFrameAnimation(target);
        graph.Model.HistoryManager.Commit();
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        using var inline = new InlineAnimationLayerViewModel(property, timeline, timeline.AllElements().Single());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        clipboard.Setup(x => x.TryGetDataAsync()).Returns(Read);
        Task paste = inline.PasteKeyFrameAtPositionAsync(
            MediaTime.FromSeconds(3),
            new AvaloniaClipboardGateway(clipboard.Object)
        );
        Assert.That(paste.IsCompleted, Is.False);
        if (change == "lock")
            graph.Model.Element.IsLocked.Value = true;
        else if (change == "replace")
            shape.Height.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        else
            inline.Dispose();
        int undo = graph.Model.HistoryManager.UndoCount;
        gate.SetResult();
        await paste;
        Assert.That(target.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(target.KeyFrames[0].Value, Is.EqualTo(20));
        if (change == "replace")
            Assert.That(((KeyFrameAnimation<float>)shape.Height.GetKeyFrameAnimation()!).KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));

        async Task<IAsyncDataTransfer?> Read()
        {
            await gate.Task;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(BeutlDataFormats.KeyFrameSelection, json));
            return data;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pasted_graph_selection_renders_in_the_timeline(bool light)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true);
        await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 20 } }
        );
        shape.Height.SetKeyFrameAnimation(animation);
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        timeline.AttachInline(property, graph.Model.Element);
        var inline = timeline.Inlines.Single(item => ReferenceEquals(item.Property, property));
        var view = new TimelineTabView { DataContext = timeline };
        graph.Window.Content = view;
        graph.Window.Width = 960;
        try
        {
            await inline.PasteKeyFrameAtPositionAsync(
                MediaTime.FromSeconds(3),
                new AvaloniaClipboardGateway(graph.Window.Clipboard!)
            );
            HeadlessTestHelpers.Render(3);
            var layer = view.GetVisualDescendants()
                .OfType<InlineAnimationLayer>()
                .Single(item => ReferenceEquals(item.DataContext, inline));
            var keys = layer
                .GetVisualDescendants()
                .OfType<AvaloniaPath>()
                .Where(item => item.DataContext is InlineKeyFrameViewModel)
                .ToArray();
            Assert.That(keys, Has.Length.EqualTo(3));
            foreach (var key in keys)
                Assert.That(
                    key.TranslatePoint(default, graph.Window)!.Value.X,
                    Is.InRange(0, graph.Window.Bounds.Width)
                );
        }
        finally
        {
            view.DataContext = null;
            timeline.DetachInline(inline);
        }
    }

    [AvaloniaTest]
    public async Task Selected_clipboard_paste_keeps_spacing_and_existing_keys_and_undo()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        IClipboard clipboard = graph.Window.Clipboard!;
        await clipboard.ClearAsync();
        graph.View.Focus();
        RawInputModifiers modifier = GraphScope.CommandModifier;
        graph.Window.KeyPress(Key.C, modifier, PhysicalKey.C, null);
        graph.Window.KeyRelease(Key.C, modifier, PhysicalKey.C, null);
        Assert.That(await clipboard.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection), Is.Not.Null);

        graph.Model.Seek(MediaTime.FromSeconds(3));
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Window.KeyPress(Key.V, modifier, PhysicalKey.V, null);
        graph.Window.KeyRelease(Key.V, modifier, PhysicalKey.V, null);
        await HeadlessTestHelpers.WaitUntilAsync(() => graph.Animation.KeyFrames.Count == 4);
        HeadlessTestHelpers.Render();
        Assert.That(
            graph.Animation.KeyFrames.Select(x => x.KeyTime.Value.ToSeconds()),
            Is.EqualTo(new[] { 0.5, 1.5, 3, 4 })
        );
        Assert.That(graph.Animation.KeyFrames.Select(x => x.Id.Value).Distinct().Count(), Is.EqualTo(4));
        Assert.That(graph.Animation.KeyFrames[2].Value, Is.EqualTo(100f));
        Assert.That(graph.Animation.KeyFrames[3].Value, Is.EqualTo(500f));
        Assert.That(graph.Model.SelectedView.Value!.KeyFrames.Count(x => x.IsSelected.Value), Is.EqualTo(2));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Keyframe_menu_paste_targets_the_clicked_key_and_preserves_cross_type_values(
        bool crossType,
        bool animationFormat
    )
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        IKeyFrame source = crossType
            ? new KeyFrame<int> { Value = { Value = 42 } }
            : new KeyFrame<float> { Value = { Value = 42 } };
        source.KeyTime.Value = MediaTime.FromSeconds(8);
        source.Easing.Value = new SplineEasing(0.2f, 0.1f, 0.6f, 0.9f);
        ICoreSerializable payload = source;
        if (animationFormat)
        {
            IKeyFrameAnimation animation = crossType ? new KeyFrameAnimation<int>() : new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(source);
            payload = animation;
        }
        ObjectRegenerator.Regenerate(payload, out string json);
        var data = new DataTransfer();
        data.Add(
            DataTransferItem.Create(
                animationFormat ? BeutlDataFormats.KeyFrameAnimation : BeutlDataFormats.KeyFrame,
                json
            )
        );
        await graph.Window.Clipboard!.SetDataAsync(data);
        graph.Model.Seek(MediaTime.FromSeconds(0.5));
        var original = graph.Second.Easing.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        var key = graph.KeyFrame(graph.Second);
        graph.RightClick(key.TranslatePoint(default, graph.Window)!.Value);
        var menuItem = ((FAMenuFlyout)key.ContextFlyout!)
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(x => Equals(x.Text, Strings.Paste));
        var keyModel = (GraphEditorKeyFrameViewModel)key.DataContext!;
        Assert.That(menuItem.Command, Is.SameAs(keyModel.PasteCommand));
        await keyModel.PasteAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(crossType ? 500f : 42f));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100f));
        Assert.That(graph.Second.Easing.Value.Ease(0.4f), Is.EqualTo(source.Easing.Value.Ease(0.4f)).Within(0.0001));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500f));
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Background_paste_keeps_pointer_position_and_full_animation_replacement(bool fullAnimation)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var source = new KeyFrame<float> { Value = { Value = 42 }, KeyTime = { Value = MediaTime.FromSeconds(8) } };
        ICoreSerializable payload = source;
        if (fullAnimation)
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(source);
            payload = animation;
        }
        ObjectRegenerator.Regenerate(payload, out string json);
        var data = new DataTransfer();
        data.Add(
            DataTransferItem.Create(
                fullAnimation ? BeutlDataFormats.KeyFrameAnimation : BeutlDataFormats.KeyFrame,
                json
            )
        );
        await graph.Window.Clipboard!.SetDataAsync(data);
        graph.Model.Seek(MediaTime.Zero);
        await graph.Model.PasteKeyFrameAtPositionAsync(
            MediaTime.FromSeconds(3),
            new AvaloniaClipboardGateway(graph.Window.Clipboard!)
        );
        Assert.That(
            graph.Animation.KeyFrames.Select(x => x.KeyTime.Value.ToSeconds()),
            Is.EqualTo(fullAnimation ? new[] { 8d } : new[] { 0.5, 1.5, 3 })
        );
        Assert.That(graph.Animation.KeyFrames[^1].Value, Is.EqualTo(42f));
    }

    [AvaloniaTest]
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public async Task Selected_keys_pasted_from_background_preserve_other_keys_and_use_the_pointer(
        bool multiple,
        bool globalClock,
        bool occupied
    )
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.Element!.Start.Value = MediaTime.FromSeconds(2);
        graph.Animation.UseGlobalClock.Value = globalClock;
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        double pasteTime = globalClock ? 5 : 3;
        KeyFrame<float>? existing = null;
        if (occupied)
        {
            existing = new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(pasteTime) },
                Value = { Value = 900 },
            };
            graph.Animation.KeyFrames.Add(existing);
        }
        graph.Model.HistoryManager.Commit();
        graph.Model.SelectedView.Value!.SetSelection(multiple ? [graph.First, third] : [graph.First]);
        string before = GraphScope.Snapshot(graph.Animation);
        Assert.That(
            await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!)),
            Is.True
        );
        graph.Model.Seek(MediaTime.Zero);
        int undo = graph.Model.HistoryManager.UndoCount;
        await graph.Model.PasteKeyFrameAtPositionAsync(
            MediaTime.FromSeconds(5),
            new AvaloniaClipboardGateway(graph.Window.Clipboard!)
        );
        Assert.That(graph.Animation.KeyFrames, Does.Contain(graph.Second));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That(
            graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()),
            Is.EqualTo(
                multiple ? new[] { 0.5, 1.5, 2.5, pasteTime, pasteTime + 2 } : new[] { 0.5, 1.5, 2.5, pasteTime }
            )
        );
        var pasted = graph.Animation.KeyFrames.Single(key => key.KeyTime.Value.ToSeconds() == pasteTime);
        Assert.That(pasted.Value, Is.EqualTo(100f));
        if (existing != null)
            Assert.That(pasted, Is.SameAs(existing));
        if (multiple)
            Assert.That(graph.Animation.KeyFrames[^1].Value, Is.EqualTo(200f));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        Assert.That(
            await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameAnimation),
            Is.Null,
            "A key selection must not advertise itself as a whole-animation replacement."
        );
        graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
    }

    [AvaloniaTest]
    [TestCase("remove")]
    [TestCase("replace")]
    [TestCase("reset")]
    [TestCase("reset-replace")]
    public async Task Collection_mutations_notify_selection_after_the_views_are_updated(string action)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var channel = graph.Model.SelectedView.Value!;
        int notifications = 0;
        channel.SelectionChanged += (_, _) =>
        {
            notifications++;
            Assert.That(channel.SelectionCount.Value, Is.EqualTo(channel.KeyFrames.Count(key => key.IsSelected.Value)));
            Assert.That(channel.KeyFrames.Select(key => key.Model), Is.EqualTo(graph.Animation.KeyFrames));
        };
        var replacement = new KeyFrame<float>
        {
            KeyTime = { Value = graph.First.KeyTime.Value },
            Value = { Value = 300 },
        };
        switch (action)
        {
            case "remove":
                graph.Animation.KeyFrames.Remove(graph.First);
                break;
            case "replace":
                graph.Animation.KeyFrames[0] = replacement;
                break;
            // A list property raises Remove, so its own list is made to raise a Reset, as another list can.
            case "reset":
                ((CoreList<IKeyFrame>)graph.Animation.KeyFrames.Value).ResetBehavior = ResetBehavior.Reset;
                graph.Animation.KeyFrames.Clear();
                break;
            case "reset-replace":
                ((CoreList<IKeyFrame>)graph.Animation.KeyFrames.Value).ResetBehavior = ResetBehavior.Reset;
                graph.Animation.KeyFrames.Replace([replacement]);
                break;
        }
        Assert.That(notifications, Is.EqualTo(1));
        Assert.That(channel.SelectionCount.Value, Is.EqualTo(action.StartsWith("reset") ? 0 : 1));
        Assert.That(graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!.Selection, Is.Null);
    }

    [AvaloniaTest]
    public async Task Removing_unselected_keys_does_not_report_a_selection_change()
    {
        using var graph = await GraphScope.CreateAsync();
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 100 } };
        graph.Animation.KeyFrames.Add(third);
        int notifications = 0;
        graph.Model.SelectedView.Value!.SelectionChanged += (_, _) => notifications++;
        graph.Animation.KeyFrames.Remove(third);
        Assert.That(notifications, Is.Zero);
        Assert.That(graph.Model.SelectedView.Value.SelectionCount.Value, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Context_menu_delete_clears_the_transform_box_before_the_next_pointer_event()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var adorner = graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!;
        Assert.That(adorner.Selection, Is.Not.Null);
        Point oldHandle = adorner.TranslatePoint(adorner.Selection!.Value.Center, graph.Window)!.Value;
        var key = graph.KeyFrame(graph.Second);
        graph.RightClick(key.TranslatePoint(default, graph.Window)!.Value);
        var delete = ((FAMenuFlyout)key.ContextFlyout!)
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => Equals(item.Text, Strings.Delete));
        delete.Command!.Execute(delete.CommandParameter);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(adorner.Selection, Is.Null);
        key.ContextFlyout.Hide();
        HeadlessTestHelpers.Render(3);
        Assert.DoesNotThrow(() =>
        {
            graph.Window.MouseDown(oldHandle, MouseButton.Left);
            graph.Window.MouseUp(oldHandle, MouseButton.Left);
        });
    }

    [AvaloniaTest]
    public async Task Delete_undo_restores_the_selected_keys()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var channel = graph.Model.SelectedView.Value!;
        graph.View.Focus();
        graph.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
        graph.Window.KeyRelease(Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(channel.SelectionCount.Value, Is.Zero);
        graph.Model.HistoryManager.Undo();
        Assert.That(
            channel.KeyFrames.Where(x => x.IsSelected.Value).Select(x => x.Model),
            Is.EqualTo(new[] { graph.First, graph.Second })
        );
        graph.Model.HistoryManager.Redo();
        Assert.That(channel.KeyFrames, Is.Empty);
        Assert.That(channel.SelectionCount.Value, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Speed_curve_is_retained_during_selection_redraws_and_rebuilt_after_edits()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.IsSpeedGraph.Value = true;
        HeadlessTestHelpers.Render(3);
        var speed = graph.View.FindControl<GraphEditorSpeedGraph>("SpeedGraph")!;
        var channel = graph.Model.SelectedView.Value!;
        var first = channel.KeyFrames[0];
        var second = channel.KeyFrames[1];
        var geometry = speed.GetCurveGeometry(first, second);
        channel.SetSelection([graph.Second]);
        HeadlessTestHelpers.Render(3);
        Assert.That(speed.GetCurveGeometry(first, second), Is.SameAs(geometry));
        foreach (
            Action edit in new Action[]
            {
                () => graph.Second.Value.Value += 50,
                () => graph.First.KeyTime.Value += MediaTime.FromSeconds(0.1),
                () => ((SplineEasing)graph.Second.Easing.Value).Y1 = -0.3f,
                () => ((SplineEasing)graph.Second.Easing.Value).X2 = 0.9f,
                () => graph.Model.ScaleY.Value *= 1.2,
                () => graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 1.2f },
                () => graph.Second.Easing.Value = new LinearEasing(),
            }
        )
        {
            edit();
            HeadlessTestHelpers.Render(3);
            var updated = speed.GetCurveGeometry(first, second);
            Assert.That(updated, Is.Not.SameAs(geometry));
            Assert.That(speed.GetCurveGeometry(first, second), Is.SameAs(updated));
            geometry = updated;
        }
    }

    [AvaloniaTest]
    public async Task Only_selected_keys_show_handles_and_escape_reverts_handle_edit()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        Assert.That(graph.Handle("ControlPoint1").IsVisible, Is.False);
        Assert.That(graph.Handle("ControlPoint2").IsVisible, Is.False);
        graph.Model.SelectedView.Value!.SetSelection([graph.Second]);
        HeadlessTestHelpers.Render();
        Assert.That(graph.Handle("ControlPoint1").IsVisible, Is.False);
        Assert.That(graph.Handle("ControlPoint2").IsVisible, Is.True);
        Assert.That(graph.KeyFrame(graph.Second).Fill, Is.Not.SameAs(graph.KeyFrame(graph.First).Fill));
        Assert.That(
            ((ISolidColorBrush)graph.KeyFrame(graph.Second).Fill!).Color,
            Is.EqualTo(((ISolidColorBrush)graph.KeyFrame(graph.Second).Stroke!).Color)
        );
        var spline = (SplineEasing)graph.Second.Easing.Value;
        float x = spline.X2,
            y = spline.Y2;
        int undo = graph.Model.HistoryManager.UndoCount;
        Point point = graph.Handle("ControlPoint2").TranslatePoint(default, graph.Window)!.Value;
        graph.HitTest(point);
        graph.Window.MouseDown(point, MouseButton.Left, RawInputModifiers.Alt);
        graph.Window.MouseMove(point + new Vector(-20, -20), RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
        graph.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        graph.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        graph.Window.MouseUp(point + new Vector(-20, -20), MouseButton.Left);
        Assert.That(spline.X2, Is.EqualTo(x));
        Assert.That(spline.Y2, Is.EqualTo(y));
        Assert.That(graph.View.ControlPointMoveState, Is.Null);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
    }

    [AvaloniaTest]
    public async Task Auto_height_tracks_values_and_resizing_and_blocks_vertical_navigation()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.AutoZoomHeight.Value = true;
        HeadlessTestHelpers.Render();
        double previous = graph.Model.ScaleY.Value;
        graph.Second.Value.Value = 1500;
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.Model.ScaleY.Value, Is.LessThan(previous));
        previous = graph.Model.ScaleY.Value;
        graph.Window.Height = 600;
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.Model.ScaleY.Value, Is.GreaterThan(previous));
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Point point = scroll.TranslatePoint(new Point(150, 150), graph.Window)!.Value;
        var offset = scroll.Offset;
        graph.HitTest(point);
        graph.Window.MouseWheel(point, new Vector(0, -1));
        HeadlessTestHelpers.Render();
        Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y));
        graph.Second.Value.Value = graph.First.Value.Value;
        graph.Model.IsSpeedGraph.Value = true;
        HeadlessTestHelpers.Render(3);
        Assert.That(double.IsFinite(graph.Model.ScaleY.Value), Is.True);
        Assert.That(double.IsFinite(graph.Model.Baseline.Value), Is.True);
    }

    [AvaloniaTest]
    [TestCase(360, false)]
    [TestCase(360, true)]
    [TestCase(960, false)]
    [TestCase(960, true)]
    public async Task Graph_toolbar_keeps_every_action_reachable_at_small_and_large_widths(int width, bool light)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true);
        graph.Window.Width = width;
        HeadlessTestHelpers.Render(3);
        var toolbar = graph.View.FindControl<WrapPanel>("GraphToolbar")!;
        var actions = toolbar.GetVisualDescendants().OfType<Button>().Where(button => button.Tag is string).ToArray();
        Assert.That(actions.Length, Is.GreaterThanOrEqualTo(10));
        foreach (var button in actions)
        {
            var bounds = new Rect(button.TranslatePoint(default, graph.Window)!.Value, button.Bounds.Size);
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(graph.Window.Bounds.Width + 1));
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(graph.Window.Bounds.Height + 1));
            Assert.That(button.Bounds.Width, Is.GreaterThan(15));
        }
    }

    [AvaloniaTest]
    [TestCase(640, false, "Button")]
    [TestCase(360, true, "Button")]
    [TestCase(640, true, "Keyboard")]
    [TestCase(360, false, "ContextMenu")]
    public async Task Velocity_picker_flyout_applies_both_influences_as_one_undo(int width, bool light, string source)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true);
        graph.Window.Width = width;
        HeadlessTestHelpers.Render(3);
        int undo = graph.Model.HistoryManager.UndoCount;
        var original = graph.Second.Easing.Value;
        var flyout = OpenVelocityFlyout(graph, source);
        Assert.That(flyout.Popup.PlacementTarget, Is.SameAs(graph.View.FindControl<Button>("VelocityButton")));
        var presenter = (DraggablePickerFlyoutPresenter)flyout.Popup.Child!;
        var numbers = presenter.GetVisualDescendants().OfType<NumericUpDown>().ToDictionary(x => x.Name!);
        Assert.That(numbers, Has.Count.EqualTo(4));
        Assert.That(presenter.Bounds.Width, Is.LessThanOrEqualTo(width));
        foreach (var number in numbers.Values)
        {
            var bounds = new Rect(number.TranslatePoint(default, presenter)!.Value, number.Bounds.Size);
            Assert.That(bounds.Width, Is.GreaterThan(100));
            Assert.That(bounds.Left, Is.GreaterThanOrEqualTo(0));
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(presenter.Bounds.Width));
        }
        numbers["IncomingSpeed"].Value = 0;
        numbers["IncomingInfluence"].Value = 45;
        numbers["OutgoingSpeed"].Value = 0;
        numbers["OutgoingInfluence"].Value = 45;
        HeadlessTestHelpers.Render(3);
        var preview = (SplineEasing)graph.Second.Easing.Value;
        Assert.That(
            preview.X1,
            Is.EqualTo(0.45f).Within(0.001),
            "Editing the picker must update the curve immediately."
        );
        Assert.That(preview.X2, Is.EqualTo(0.55f).Within(0.001));
        Assert.That(preview.Y1, Is.Zero);
        Assert.That(preview.Y2, Is.EqualTo(1));
        Assert.That(graph.Model.HistoryManager.IsEditing, Is.True, "The preview holds an edit session.");
        graph.Model.HistoryManager.Commit();
        Assert.That(
            graph.Model.HistoryManager.UndoCount,
            Is.EqualTo(undo),
            "A preview must not leak into an unrelated history commit."
        );
        PickerButton(flyout, "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(flyout.IsOpen, Is.False);
        var easing = (SplineEasing)graph.Second.Easing.Value;
        Assert.That(easing.X1, Is.EqualTo(0.45f).Within(0.001));
        Assert.That(easing.X2, Is.EqualTo(0.55f).Within(0.001));
        Assert.That(easing.Y1, Is.Zero);
        Assert.That(easing.Y2, Is.EqualTo(1));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        Assert.That(((SplineEasing)graph.Second.Easing.Value).X1, Is.EqualTo(0.25f));
        Assert.That(((SplineEasing)graph.Second.Easing.Value).Y1, Is.EqualTo(0.25f));
        graph.Model.HistoryManager.Redo();
        Assert.That(((SplineEasing)graph.Second.Easing.Value).X1, Is.EqualTo(0.45f).Within(0.001));
    }

    [AvaloniaTest]
    [TestCase("DismissButton")]
    [TestCase("CloseButton")]
    [TestCase("Escape")]
    [TestCase("Outside")]
    [TestCase("Detach")]
    public async Task Velocity_picker_dismissal_discards_edits(string dismiss)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        int undo = graph.Model.HistoryManager.UndoCount;
        var original = graph.Second.Easing.Value;
        var flyout = OpenVelocityFlyout(graph, "Button");
        var presenter = (DraggablePickerFlyoutPresenter)flyout.Popup.Child!;
        foreach (var number in presenter.GetVisualDescendants().OfType<NumericUpDown>())
            number.Value = 45;
        Assert.That(graph.Second.Easing.Value, Is.Not.SameAs(original));
        Assert.That(((SplineEasing)graph.Second.Easing.Value).X1, Is.EqualTo(0.45f).Within(0.001));
        Assert.That(graph.Model.HistoryManager.IsEditing, Is.True);
        switch (dismiss)
        {
            case "DismissButton":
            case "CloseButton":
                Assert.That(PickerButton(flyout, dismiss).IsEffectivelyVisible, Is.True);
                PickerButton(flyout, dismiss).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case "Escape":
                graph.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                graph.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                break;
            case "Outside":
                graph.Window.MouseDown(new Point(10, 100), MouseButton.Left);
                graph.Window.MouseUp(new Point(10, 100), MouseButton.Left);
                break;
            case "Detach":
                graph.View.DataContext = null;
                break;
        }
        HeadlessTestHelpers.Render(3);
        Assert.That(flyout.IsOpen, Is.False);
        Assert.That(graph.View.VelocityFlyout, Is.Null);
        var easing = (SplineEasing)graph.Second.Easing.Value;
        Assert.That(easing, Is.SameAs(original));
        Assert.That((easing.X1, easing.Y1, easing.X2, easing.Y2), Is.EqualTo((0.25f, 0.25f, 0.75f, 0.75f)));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.Model.HistoryManager.IsEditing, Is.False);
        Assert.That(graph.Model.HistoryManager.HasPendingOperations, Is.False);
        Assert.That(graph.Model.SelectedView.Value!.KeyFrames.Count(x => x.IsSelected.Value), Is.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Velocity_picker_header_drag_moves_the_flyout_and_release_ends_the_drag(bool light)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true);
        var flyout = OpenVelocityFlyout(graph, "Button");
        var header = flyout.Popup.Child!.GetVisualDescendants().OfType<Panel>().Single(x => x.Name == "DragArea");
        Point from = header.TranslatePoint(new Point(100, 20), graph.Window)!.Value;
        double x = flyout.Popup.HorizontalOffset,
            y = flyout.Popup.VerticalOffset;
        graph.HitTest(from);
        graph.Window.MouseDown(from, MouseButton.Left);
        foreach (var delta in new[] { new Vector(12, -12), new Vector(30, -55) })
        {
            graph.Window.MouseMove(from + delta, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(3);
            Assert.That(flyout.Popup.HorizontalOffset, Is.EqualTo(x + delta.X).Within(0.01));
            Assert.That(flyout.Popup.VerticalOffset, Is.EqualTo(y + delta.Y).Within(0.01));
            Assert.That(flyout.IsOpen, Is.True);
        }
        graph.Window.MouseUp(from + new Vector(30, -55), MouseButton.Left);
        graph.Window.MouseMove(header.TranslatePoint(new Point(130, 20), graph.Window)!.Value);
        Assert.That(flyout.Popup.HorizontalOffset, Is.EqualTo(x + 30).Within(0.01));
        Assert.That(flyout.Popup.VerticalOffset, Is.EqualTo(y - 55).Within(0.01));
        flyout.Hide();
    }

    [AvaloniaTest]
    public async Task Velocity_picker_cancel_restores_non_spline_easing_and_notifies_the_scene()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var original = graph.Second.Easing.Value = new LinearEasing();
        graph.Model.HistoryManager.Commit();
        int edits = 0;
        EventHandler edited = (_, _) => edits++;
        graph.Model.Scene.Edited += edited;
        try
        {
            var flyout = OpenVelocityFlyout(graph, "Button");
            flyout
                .Popup.Child!.GetVisualDescendants()
                .OfType<NumericUpDown>()
                .Single(x => x.Name == "IncomingSpeed")
                .Value = 0;
            Assert.That(graph.Second.Easing.Value, Is.TypeOf<SplineEasing>());
            Assert.That(edits, Is.GreaterThan(0), "Preview edits must notify the renderer without a history commit.");
            int previews = edits;
            flyout.Hide();
            Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
            Assert.That(edits, Is.GreaterThan(previews), "Cancel must redraw the original easing too.");
        }
        finally
        {
            graph.Model.Scene.Edited -= edited;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Velocity_picker_closes_without_history_when_nothing_changed(bool editAndRevert)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var original = graph.Second.Easing.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        var flyout = OpenVelocityFlyout(graph, "Button");
        if (editAndRevert)
        {
            var number = flyout
                .Popup.Child!.GetVisualDescendants()
                .OfType<NumericUpDown>()
                .Single(x => x.Name == "IncomingInfluence");
            decimal? value = number.Value;
            number.Value = 45;
            number.Value = value;
        }
        PickerButton(flyout, "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.Model.HistoryManager.HasPendingOperations, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Velocity_picker_does_not_discard_or_combine_an_earlier_pending_edit(bool confirm)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.First.Value.Value = 120;
        var original = graph.Second.Easing.Value;
        var flyout = OpenVelocityFlyout(graph, "Button");
        flyout
            .Popup.Child!.GetVisualDescendants()
            .OfType<NumericUpDown>()
            .Single(x => x.Name == "IncomingSpeed")
            .Value = 0;
        if (confirm)
            PickerButton(flyout, "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else
            flyout.Hide();
        Assert.That(graph.First.Value.Value, Is.EqualTo(120));
        if (confirm)
        {
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 2));
            graph.Model.HistoryManager.Undo();
            Assert.That(graph.First.Value.Value, Is.EqualTo(120));
            Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        }
        else
        {
            // The preview's session gave the earlier edit its own entry, which the cancel keeps.
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
            Assert.That(graph.Model.HistoryManager.HasPendingOperations, Is.False);
            Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        }
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
    }

    [AvaloniaTest]
    public async Task Undo_closes_the_velocity_preview_before_reverting_the_previous_edit()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.First.Value.Value = 120;
        graph.Model.HistoryManager.Commit();
        var original = graph.Second.Easing.Value;
        var flyout = OpenVelocityFlyout(graph, "Button");
        flyout
            .Popup.Child!.GetVisualDescendants()
            .OfType<NumericUpDown>()
            .Single(x => x.Name == "IncomingSpeed")
            .Value = 0;
        graph.Model.HistoryManager.Undo();
        Assert.That(flyout.IsOpen, Is.False);
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
    }

    [AvaloniaTest]
    public async Task Velocity_preview_leaves_no_session_when_a_queued_edit_closes_the_flyout()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var history = graph.Model.HistoryManager;
        // As with the nudge window: a session that BeforeMutation completes, and an edit queued behind it.
        var other = history.BeginEdit("Other");
        using IDisposable completeOther = history.BeforeMutation.Subscribe(_ =>
        {
            if (other.IsOpen)
                other.Complete();
        });
        Task queued = history.RunAfterEditAsync(() => graph.Model.SelectedView.Value!.SetSelection([graph.First]));
        var flyout = OpenVelocityFlyout(graph, "Button");

        // The preview flushes history first, which runs the queued edit, and that closes the flyout.
        flyout
            .Popup.Child!.GetVisualDescendants()
            .OfType<NumericUpDown>()
            .Single(x => x.Name == "IncomingSpeed")
            .Value = 0;
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(queued.IsCompleted, Is.True);
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(history.IsEditing, Is.False, "No session may outlive the flyout.");
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Velocity_picker_disables_the_missing_side_at_endpoints(bool first)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.SelectedView.Value!.SetSelection([first ? graph.First : graph.Second]);
        var flyout = OpenVelocityFlyout(graph, "Button");
        var numbers = flyout.Popup.Child!.GetVisualDescendants().OfType<NumericUpDown>().ToDictionary(x => x.Name!);
        Assert.That(numbers["IncomingSpeed"].IsEffectivelyEnabled, Is.EqualTo(!first));
        Assert.That(numbers["IncomingInfluence"].IsEffectivelyEnabled, Is.EqualTo(!first));
        Assert.That(numbers["OutgoingSpeed"].IsEffectivelyEnabled, Is.EqualTo(first));
        Assert.That(numbers["OutgoingInfluence"].IsEffectivelyEnabled, Is.EqualTo(first));
        flyout.Hide();
    }

    private static KeyFrameVelocityFlyout OpenVelocityFlyout(GraphScope graph, string source)
    {
        if (source == "Keyboard")
        {
            graph.View.Focus();
            graph.Window.KeyPress(Key.K, GraphScope.CommandModifier | RawInputModifiers.Shift, PhysicalKey.None, "k");
            graph.Window.KeyRelease(Key.K, GraphScope.CommandModifier | RawInputModifiers.Shift, PhysicalKey.None, "k");
        }
        else if (source == "ContextMenu")
        {
            graph.BackgroundMenu.ShowAt(graph.View.FindControl<Panel>("graphPanel")!);
            HeadlessTestHelpers.Render();
            graph
                .BackgroundMenu.Items.OfType<FAMenuFlyoutItem>()
                .Single(x => Equals(x.Tag, "Velocity"))
                .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            graph.BackgroundMenu.Hide();
        }
        else
            graph.View.FindControl<Button>("VelocityButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.View.VelocityFlyout, Is.Not.Null);
        Assert.That(graph.View.VelocityFlyout!.IsOpen, Is.True);
        Assert.That(graph.View.VelocityFlyout.Popup.Child, Is.TypeOf<DraggablePickerFlyoutPresenter>());
        Assert.That(graph.Window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
        return graph.View.VelocityFlyout;
    }

    private static Button PickerButton(KeyFrameVelocityFlyout flyout, string name) =>
        flyout.Popup.Child!.GetVisualDescendants().OfType<Button>().Single(x => x.Name == name);

    [AvaloniaTest]
    [TestCase(typeof(CustomQuadraticEasing))]
    [TestCase(typeof(CustomSplineEasing))]
    [TestCase(typeof(HoldEasing))]
    public async Task Unsupported_easing_reversal_leaves_the_entire_animation_unchanged(Type easingType)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var original = (Easing)Activator.CreateInstance(easingType)!;
        graph.Second.Easing.Value = original;
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2.5) },
            Value = { Value = 200 },
            Easing = { Value = new SplineEasing(0.25f, 0.2f, 0.75f, 0.8f) },
        };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.SelectedView.Value!.SetSelection(graph.Animation.KeyFrames);
        graph.Model.HistoryManager.Commit();
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value);
        string before = GraphScope.Snapshot(graph.Animation);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Model.HistoryManager.ExecuteInTransaction(() =>
            snapshot.Apply(entry => (3 - entry.Time.ToSeconds(), entry.Number * 2), -1, 2, transformHandles: true)
        );
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.Model.HistoryManager.HasPendingOperations, Is.False);
        Assert.That(graph.Model.SelectedView.Value.SelectionCount.Value, Is.EqualTo(3));

        graph.Model.HistoryManager.ExecuteInTransaction(() =>
            snapshot.Apply(entry => (entry.Time.ToSeconds() + 0.2, entry.Number + 10))
        );
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.7).Within(0.00001));
        Assert.That(graph.First.Value.Value, Is.EqualTo(110));
        string moved = GraphScope.Snapshot(graph.Animation);
        graph.Model.HistoryManager.ExecuteInTransaction(() =>
            snapshot.Apply(entry => (3 - entry.Time.ToSeconds(), entry.Number * 2), -1, 2, transformHandles: true)
        );
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(moved));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Dragging_an_unsupported_easing_past_the_anchor_does_not_commit_an_edit(bool cancel)
    {
        using var graph = await GraphScope.CreateAsync(light: cancel, separateHandles: true);
        graph.Second.Easing.Value = new CustomQuadraticEasing();
        graph.Model.HistoryManager.Commit();
        HeadlessTestHelpers.Render();
        string before = GraphScope.Snapshot(graph.Animation);
        Point first = graph.KeyFrame(graph.First).TranslatePoint(default, graph.Window)!.Value;
        Point second = graph.KeyFrame(graph.Second).TranslatePoint(default, graph.Window)!.Value;
        Point start = new(second.X, (first.Y + second.Y) / 2);
        Point end = new(first.X - (second.X - first.X) / 2, start.Y);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.HitTest(start);
        graph.Window.MouseDown(start, MouseButton.Left);
        graph.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
        if (cancel)
        {
            graph.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            graph.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        }
        graph.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task Unsupported_easing_outside_the_selection_does_not_block_reversal()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Second.Easing.Value = new CubicEaseIn();
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2.5) },
            Value = { Value = 200 },
            Easing = { Value = new CustomQuadraticEasing() },
        };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.HistoryManager.Commit();
        var original = third.Easing.Value;
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value!);
        snapshot.Apply(entry => (2 - entry.Time.ToSeconds(), entry.Number), -1, transformHandles: true);
        Assert.That(graph.Animation.KeyFrames[0], Is.SameAs(graph.Second));
        Assert.That(graph.First.Easing.Value, Is.TypeOf<CubicEaseOut>());
        Assert.That(third.Easing.Value, Is.SameAs(original));
        Assert.That(third.KeyTime.Value.ToSeconds(), Is.EqualTo(2.5));
    }

    public sealed class CustomQuadraticEasing : Easing
    {
        public override float Ease(float progress) => progress * progress;
    }

    public sealed class CustomSplineEasing() : SplineEasing(0.25f, 0.2f, 0.75f, 0.8f)
    {
        public override float Ease(float progress) => progress * progress;
    }

    [AvaloniaTest]
    [TestCase(typeof(LinearEasing), typeof(LinearEasing))]
    [TestCase(typeof(QuadraticEaseInOut), typeof(QuadraticEaseInOut))]
    [TestCase(typeof(CubicEaseInOut), typeof(CubicEaseInOut))]
    [TestCase(typeof(QuarticEaseInOut), typeof(QuarticEaseInOut))]
    [TestCase(typeof(QuinticEaseInOut), typeof(QuinticEaseInOut))]
    [TestCase(typeof(SineEaseInOut), typeof(SineEaseInOut))]
    [TestCase(typeof(CircularEaseInOut), typeof(CircularEaseInOut))]
    [TestCase(typeof(ExponentialEaseInOut), typeof(ExponentialEaseInOut))]
    [TestCase(typeof(ElasticEaseInOut), typeof(ElasticEaseInOut))]
    [TestCase(typeof(BackEaseInOut), typeof(BackEaseInOut))]
    [TestCase(typeof(BounceEaseInOut), typeof(BounceEaseInOut))]
    [TestCase(typeof(QuadraticEaseIn), typeof(QuadraticEaseOut))]
    [TestCase(typeof(QuadraticEaseOut), typeof(QuadraticEaseIn))]
    [TestCase(typeof(CubicEaseIn), typeof(CubicEaseOut))]
    [TestCase(typeof(CubicEaseOut), typeof(CubicEaseIn))]
    [TestCase(typeof(QuarticEaseIn), typeof(QuarticEaseOut))]
    [TestCase(typeof(QuarticEaseOut), typeof(QuarticEaseIn))]
    [TestCase(typeof(QuinticEaseIn), typeof(QuinticEaseOut))]
    [TestCase(typeof(QuinticEaseOut), typeof(QuinticEaseIn))]
    [TestCase(typeof(SineEaseIn), typeof(SineEaseOut))]
    [TestCase(typeof(SineEaseOut), typeof(SineEaseIn))]
    [TestCase(typeof(CircularEaseIn), typeof(CircularEaseOut))]
    [TestCase(typeof(CircularEaseOut), typeof(CircularEaseIn))]
    [TestCase(typeof(ExponentialEaseIn), typeof(ExponentialEaseOut))]
    [TestCase(typeof(ExponentialEaseOut), typeof(ExponentialEaseIn))]
    [TestCase(typeof(ElasticEaseIn), typeof(ElasticEaseOut))]
    [TestCase(typeof(ElasticEaseOut), typeof(ElasticEaseIn))]
    [TestCase(typeof(BackEaseIn), typeof(BackEaseOut))]
    [TestCase(typeof(BackEaseOut), typeof(BackEaseIn))]
    [TestCase(typeof(BounceEaseIn), typeof(BounceEaseOut))]
    [TestCase(typeof(BounceEaseOut), typeof(BounceEaseIn))]
    public async Task Reversing_selection_mirrors_directional_easing_and_preserves_undo(
        Type sourceType,
        Type reversedType
    )
    {
        using var graph = await GraphScope.CreateAsync(
            light: sourceType == typeof(CubicEaseOut),
            separateHandles: true
        );
        var original = (Easing)Activator.CreateInstance(sourceType)!;
        var firstEasing = graph.First.Easing.Value;
        graph.Second.Easing.Value = original;
        graph.Model.HistoryManager.Commit();
        HeadlessTestHelpers.Render();
        Point first = graph.KeyFrame(graph.First).TranslatePoint(default, graph.Window)!.Value;
        Point second = graph.KeyFrame(graph.Second).TranslatePoint(default, graph.Window)!.Value;
        Point start = new(second.X, (first.Y + second.Y) / 2);
        Point end = new(first.X - (second.X - first.X) / 2, start.Y);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Drag(start, end);
        Assert.That(graph.Animation.KeyFrames[0], Is.SameAs(graph.Second));
        Assert.That(graph.First.Easing.Value.GetType(), Is.EqualTo(reversedType));
        for (int i = 0; i <= 100; i++)
            Assert.That(
                graph.First.Easing.Value.Ease(i / 100f),
                Is.EqualTo(1 - original.Ease(1 - i / 100f)).Within(0.00001)
            );
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        // The reversed result must remain an ordinary, serializable built-in easing.
        ObjectRegenerator.Regenerate(graph.Animation, out KeyFrameAnimation<float> restored);
        Assert.That(restored.KeyFrames[1].Easing.Value.GetType(), Is.EqualTo(reversedType));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
        Assert.That(graph.First.Easing.Value, Is.SameAs(firstEasing));
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.5));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
        graph.Model.HistoryManager.Redo();
        Assert.That(graph.First.Easing.Value.GetType(), Is.EqualTo(reversedType));
    }

    [AvaloniaTest]
    public async Task Reversing_selection_reverses_bezier_handles_and_key_order()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Second.Easing.Value = new SplineEasing(0.25f, 0.1f, 0.8f, 0.9f);
        graph.Model.HistoryManager.Commit();
        var reference = new SplineEasing(0.25f, 0.1f, 0.8f, 0.9f);
        HeadlessTestHelpers.Render();
        Point first = graph.KeyFrame(graph.First).TranslatePoint(default, graph.Window)!.Value;
        Point second = graph.KeyFrame(graph.Second).TranslatePoint(default, graph.Window)!.Value;
        Point start = new(second.X, (first.Y + second.Y) / 2);
        Point end = new(first.X - (second.X - first.X) / 2, start.Y);
        graph.Drag(start, end);
        Assert.That(graph.Animation.KeyFrames[0], Is.SameAs(graph.Second));
        Assert.That(graph.Animation.KeyFrames[1], Is.SameAs(graph.First));
        Assert.That(graph.First.Easing.Value, Is.TypeOf<SplineEasing>());
        Assert.That(graph.First.Easing.Value.Ease(0.25f), Is.EqualTo(1 - reference.Ease(0.75f)).Within(0.001));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
    }

    [AvaloniaTest]
    public async Task Fit_speed_selection_includes_the_peak_between_zero_velocity_keys()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Second.Easing.Value = new SplineEasing(1f / 3, 0, 2f / 3, 1);
        graph.Model.IsSpeedGraph.Value = true;
        HeadlessTestHelpers.Render(3);
        graph.View.Focus();
        graph.PressKey(Key.F, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(3);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        double peakY = graph.Model.Baseline.Value - 600 * graph.Model.ScaleY.Value - scroll.Offset.Y;
        Assert.That(peakY, Is.InRange(0, scroll.Viewport.Height));
        Assert.That(graph.Model.Baseline.Value - scroll.Offset.Y, Is.InRange(0, scroll.Viewport.Height));
    }

    // The ease line binds Model.Easing.Value, which the easing property notifies itself.
    [AvaloniaTest]
    public async Task Ease_line_follows_a_new_easing()
    {
        using var graph = await GraphScope.CreateAsync();
        var easing = new CubicEaseIn();

        graph.Second.Easing.Value = easing;
        HeadlessTestHelpers.Render();

        EaseLine line = graph
            .View.GetVisualDescendants()
            .OfType<EaseLine>()
            .Single(x => x.DataContext is GraphEditorKeyFrameViewModel model && model.Model == graph.Second);
        Assert.That(line.Easing, Is.SameAs(easing));
    }
}
