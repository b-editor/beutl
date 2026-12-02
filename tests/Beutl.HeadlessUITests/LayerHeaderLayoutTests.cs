using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class LayerHeaderLayoutTests
{
    [AvaloniaTest]
    [TestCase(275, LayerHeaderLayout.Full)]
    [TestCase(220, LayerHeaderLayout.Toggles)]
    [TestCase(120, LayerHeaderLayout.Name)]
    [TestCase(14, LayerHeaderLayout.HandleOnly)]
    public async Task A_narrow_header_hides_its_controls_and_offers_them_on_the_handle(
        double width, LayerHeaderLayout expected)
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync(
            "layer-header-layout", MediaTime.FromSeconds(10),
            [new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => new RectShape()))],
            theme: ThemeVariant.Dark);
        var grid = host.View.FindControl<Grid>("grid")!;
        grid.ColumnDefinitions[0].Width = new GridLength(width);
        HeadlessTestHelpers.Render(3);

        LayerHeader header = host.View.GetVisualDescendants().OfType<LayerHeader>()
            .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
        Border handle = header.FindControl<Border>("border")!;
        HeadlessCapture.SaveIfRequested(host.View, nameof(LayerHeaderLayoutTests), $"header-{width}");

        Assert.Multiple(() =>
        {
            Assert.That(header.HeaderLayout, Is.EqualTo(expected));
            Assert.That(header.FindControl<TextBox>("NameTextBox")!.IsVisible, Is.EqualTo(expected >= LayerHeaderLayout.Name));
            Assert.That(header.FindControl<StackPanel>("TogglePanel")!.IsVisible, Is.EqualTo(expected >= LayerHeaderLayout.Toggles));
            Assert.That(header.FindControl<SimpleColorPickerButton>("ColorButton")!.IsVisible, Is.EqualTo(expected == LayerHeaderLayout.Full));
            Assert.That(handle.IsEffectivelyVisible && handle.Bounds.Width > 0, Is.True);
            Assert.That(host.View.FindControl<Control>("ToolBar")!.IsVisible, Is.EqualTo(width >= TimelineTabView.ToolBarMinWidth));
        });

        if (expected == LayerHeaderLayout.Full)
        {
            Assert.That(handle.ContextFlyout, Is.Null);
            return;
        }

        var menu = (FAMenuFlyout)handle.ContextFlyout!;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(LayerHeaderLayoutTests), $"menu-{width}");
        string[] shown = menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)
            .Select(item => item.Text!).ToArray();
        int expectedCount = (expected < LayerHeaderLayout.Name ? 1 : 0)
                            + (expected < LayerHeaderLayout.Toggles ? 4 : 0)
                            + 1;
        Assert.That(shown, Has.Length.EqualTo(expectedCount));

        // The lock item toggles the layer's lock like the header's button.
        if (expected < LayerHeaderLayout.Toggles)
        {
            var model = (LayerHeaderViewModel)header.DataContext!;
            FAToggleMenuFlyoutItem lockItem = menu.Items.OfType<FAToggleMenuFlyoutItem>().First();
            HeadlessTestHelpers.Click(lockItem, move: true);
            HeadlessTestHelpers.Render(2);
            Assert.That(model.IsLocked.Value, Is.True);
        }

        menu.Hide();
    }

    [AvaloniaTest]
    [TestCase(275, InlineAnimationLayerHeaderLayout.Full)]
    [TestCase(220, InlineAnimationLayerHeaderLayout.Full)]
    [TestCase(120, InlineAnimationLayerHeaderLayout.Name)]
    [TestCase(14, InlineAnimationLayerHeaderLayout.HandleOnly)]
    public async Task A_narrow_inline_animation_header_hides_its_controls_and_offers_them_on_the_handle(
        double width, InlineAnimationLayerHeaderLayout expected)
    {
        await TestReset.ResetShellAsync();
        var shape = new RectShape();
        using var host = await TimelineTestHost.CreateAsync(
            "inline-header-layout", MediaTime.FromSeconds(10),
            [new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => shape))],
            theme: ThemeVariant.Dark);
        Element animated = host.Scene.Children.Single(clip => clip.ZIndex.Value == 0);
        var widthProp = (AnimatableProperty<float>)shape.Width;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.5) },
            Value = { Value = 100 },
        });
        widthProp.SetKeyFrameAnimation(animation);
        host.Model.AttachInline(new AnimatablePropertyAdapter<float>(widthProp, shape), animated);

        var grid = host.View.FindControl<Grid>("grid")!;
        grid.ColumnDefinitions[0].Width = new GridLength(width);
        HeadlessTestHelpers.Render(3);

        InlineAnimationLayerHeader inlineHeader = host.View.GetVisualDescendants()
            .OfType<InlineAnimationLayerHeader>().Single();
        Border handle = inlineHeader.FindControl<Border>("border")!;

        Assert.Multiple(() =>
        {
            Assert.That(inlineHeader.HeaderLayout, Is.EqualTo(expected));
            Assert.That(inlineHeader.FindControl<TextBox>("NameTextBox")!.IsVisible,
                Is.EqualTo(expected >= InlineAnimationLayerHeaderLayout.Name));
            Assert.That(inlineHeader.FindControl<Button>("CloseButton")!.IsVisible,
                Is.EqualTo(expected == InlineAnimationLayerHeaderLayout.Full));
            Assert.That(inlineHeader.FindControl<Button>("OpenTabButton")!.IsVisible,
                Is.EqualTo(expected == InlineAnimationLayerHeaderLayout.Full));
            Assert.That(handle.IsEffectivelyVisible && handle.Bounds.Width > 0, Is.True);
            Assert.That(handle.Bounds.X, Is.EqualTo(expected == InlineAnimationLayerHeaderLayout.HandleOnly ? 0 : InlineAnimationLayerHeader.IndentWidth));
        });

        if (expected == InlineAnimationLayerHeaderLayout.Full)
        {
            Assert.That(handle.ContextFlyout, Is.Null);
            return;
        }

        var menu = (FAMenuFlyout)handle.ContextFlyout!;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);
        FAMenuFlyoutItem[] shown = menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible).ToArray();
        Assert.That(shown, Has.Length.EqualTo(2));

        // Clicking Close in the handle menu closes the inline row.
        FAMenuFlyoutItem closeItem = shown[1];
        HeadlessTestHelpers.Click(closeItem, move: true);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.LayerHeaders[0].Inlines, Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_header_width_is_saved_with_the_tab_state()
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync("layer-header-width-state", MediaTime.FromSeconds(10));
        var grid = host.View.FindControl<Grid>("grid")!;
        HeadlessTestHelpers.Render(2);
        Assert.That(grid.ColumnDefinitions[0].ActualWidth, Is.EqualTo(TimelineTabViewModel.DefaultHeaderWidth));

        host.Model.HeaderWidth.Value = 120;
        var json = new JsonObject();
        host.Model.WriteToJson(json);
        host.Model.HeaderWidth.Value = TimelineTabViewModel.DefaultHeaderWidth;
        host.Model.ReadFromJson(json);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(host.Model.HeaderWidth.Value, Is.EqualTo(120));
            Assert.That(grid.ColumnDefinitions[0].ActualWidth, Is.EqualTo(120));
        });

        // A width saved in a wider tab leaves the timeline on screen, and comes back when the tab is wide again.
        // The 390 px snap of a finished drag does not hold the column wide.
        grid.ColumnDefinitions[0].MinWidth = 390;
        grid.ColumnDefinitions[0].MaxWidth = 390;
        host.Model.HeaderWidth.Value = 2000;
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(grid.ColumnDefinitions[0].ActualWidth,
                Is.EqualTo(grid.Bounds.Width - TimelineTabView.TimelineMinWidth));
            Assert.That(host.Model.HeaderWidth.Value, Is.EqualTo(2000));
        });
    }
}
