using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class InlineAnimationLayerHeaderLayoutTests
{
    [AvaloniaTest]
    [TestCase(275, InlineAnimationLayerHeaderLayout.Full)]
    [TestCase(150, InlineAnimationLayerHeaderLayout.Compact)]
    [TestCase(130, InlineAnimationLayerHeaderLayout.CloseOnly)]
    [TestCase(100, InlineAnimationLayerHeaderLayout.Name)]
    [TestCase(14, InlineAnimationLayerHeaderLayout.HandleOnly)]
    public async Task A_narrow_inline_header_hides_its_buttons_and_offers_them_on_the_handle(
        double width,
        InlineAnimationLayerHeaderLayout expected
    )
    {
        await TestReset.ResetShellAsync();
        using TimelineTestHost host = await CreateHostAsync("inline-header-layout");
        Grid grid = host.View.FindControl<Grid>("grid")!;
        grid.ColumnDefinitions[0].Width = new GridLength(width);
        HeadlessTestHelpers.Render(3);

        InlineAnimationLayerHeader header = FindHeader(host);
        Border handle = header.FindControl<Border>("border")!;
        var root = (Grid)header.Content!;
        HeadlessCapture.SaveIfRequested(host.View, nameof(InlineAnimationLayerHeaderLayoutTests), $"inline-{width}");

        Assert.Multiple(() =>
        {
            Assert.That(header.HeaderLayout, Is.EqualTo(expected));
            Assert.That(
                root.ColumnDefinitions[0].Width.Value,
                Is.EqualTo(expected == InlineAnimationLayerHeaderLayout.Full ? 14 : 0)
            );
            Assert.That(
                header.FindControl<TextBox>("NameTextBox")!.IsVisible,
                Is.EqualTo(expected >= InlineAnimationLayerHeaderLayout.Name)
            );
            Assert.That(
                header.FindControl<Button>("CloseButton")!.IsVisible,
                Is.EqualTo(expected >= InlineAnimationLayerHeaderLayout.CloseOnly)
            );
            Assert.That(
                header.FindControl<Button>("OpenButton")!.IsVisible,
                Is.EqualTo(expected >= InlineAnimationLayerHeaderLayout.Compact)
            );
            Assert.That(handle.IsEffectivelyVisible && handle.Bounds.Width > 0, Is.True);
            Assert.That(
                handle.Bounds.X,
                Is.EqualTo(expected == InlineAnimationLayerHeaderLayout.Full ? 14 : 0).Within(0.5)
            );
        });

        // Compact hides only the indent, which no menu item stands for, so the handle has no menu there.
        if (expected is InlineAnimationLayerHeaderLayout.Full or InlineAnimationLayerHeaderLayout.Compact)
        {
            Assert.That(handle.ContextFlyout, Is.Null);
            return;
        }

        Assert.That(handle.ContextFlyout, Is.Not.Null);
        var menu = (FAMenuFlyout)handle.ContextFlyout!;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(
            menu.Popup.Child!,
            nameof(InlineAnimationLayerHeaderLayoutTests),
            $"menu-{width}"
        );
        string[] shown = menu
            .Items.OfType<FAMenuFlyoutItem>()
            .Where(item => item.IsVisible)
            .Select(item => item.Text!)
            .ToArray();
        string[] expectedItems =
            expected == InlineAnimationLayerHeaderLayout.CloseOnly
                ? [Strings.OpenInTab]
                : [Strings.Close, Strings.OpenInTab];
        Assert.That(shown, Is.EqualTo(expectedItems));
        menu.Hide();
    }

    [AvaloniaTest]
    public async Task The_inline_handle_menu_opens_the_animation_in_a_tab()
    {
        await TestReset.ResetShellAsync();
        using TimelineTestHost host = await CreateHostAsync("inline-header-open");
        InlineAnimationLayerHeader header = NarrowToHandleOnly(host);
        var editor = (EditViewModel)host.Model.EditorContext;
        Assert.That(editor.FindToolTab<GraphEditorTabViewModel>(), Is.Null);

        ShowMenu(header.FindControl<Border>("border")!, Strings.OpenInTab);

        Assert.Multiple(() =>
        {
            Assert.That(host.Model.Inlines, Has.Count.EqualTo(1));
            Assert.That(editor.FindToolTab<GraphEditorTabViewModel>(), Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_inline_handle_menu_closes_the_row()
    {
        await TestReset.ResetShellAsync();
        using TimelineTestHost host = await CreateHostAsync("inline-header-close");
        InlineAnimationLayerHeader header = NarrowToHandleOnly(host);

        ShowMenu(header.FindControl<Border>("border")!, Strings.Close);

        Assert.That(host.Model.Inlines, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_widened_inline_header_brings_its_controls_back()
    {
        await TestReset.ResetShellAsync();
        using TimelineTestHost host = await CreateHostAsync("inline-header-widen");
        InlineAnimationLayerHeader header = NarrowToHandleOnly(host);
        Border handle = header.FindControl<Border>("border")!;
        Assert.That(handle.ContextFlyout, Is.Not.Null);

        host.View.FindControl<Grid>("grid")!.ColumnDefinitions[0].Width = new GridLength(275);
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(header.HeaderLayout, Is.EqualTo(InlineAnimationLayerHeaderLayout.Full));
            Assert.That(handle.ContextFlyout, Is.Null);
            Assert.That(header.FindControl<TextBox>("NameTextBox")!.IsVisible, Is.True);
            Assert.That(header.FindControl<Button>("CloseButton")!.IsVisible, Is.True);
            Assert.That(header.FindControl<Button>("OpenButton")!.IsVisible, Is.True);
            Assert.That(((Grid)header.Content!).ColumnDefinitions[0].Width.Value, Is.EqualTo(14));
        });
    }

    [Test]
    [TestCase(160, InlineAnimationLayerHeaderLayout.Full)]
    [TestCase(159, InlineAnimationLayerHeaderLayout.Compact)]
    [TestCase(146, InlineAnimationLayerHeaderLayout.Compact)]
    [TestCase(145, InlineAnimationLayerHeaderLayout.CloseOnly)]
    [TestCase(116, InlineAnimationLayerHeaderLayout.CloseOnly)]
    [TestCase(115, InlineAnimationLayerHeaderLayout.Name)]
    [TestCase(80, InlineAnimationLayerHeaderLayout.Name)]
    [TestCase(79, InlineAnimationLayerHeaderLayout.HandleOnly)]
    public void The_inline_layout_steps_where_its_controls_stop_fitting(
        double width,
        InlineAnimationLayerHeaderLayout expected
    )
    {
        Assert.That(InlineAnimationLayerHeader.GetLayout(width), Is.EqualTo(expected));
    }

    private static async Task<TimelineTestHost> CreateHostAsync(string name)
    {
        var shape = new RectShape();
        TimelineTestHost host = await TimelineTestHost.CreateAsync(
            name,
            MediaTime.FromSeconds(10),
            [
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() => shape)
                ),
            ],
            theme: ThemeVariant.Dark
        );

        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 100 } }
        );
        shape.Width.SetKeyFrameAnimation(animation);
        host.Model.AttachInline(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape),
            host.Scene.Children.Single()
        );
        HeadlessTestHelpers.Render(3);
        return host;
    }

    private static InlineAnimationLayerHeader NarrowToHandleOnly(TimelineTestHost host)
    {
        host.View.FindControl<Grid>("grid")!.ColumnDefinitions[0].Width = new GridLength(14);
        HeadlessTestHelpers.Render(3);
        InlineAnimationLayerHeader header = FindHeader(host);
        Assert.That(header.HeaderLayout, Is.EqualTo(InlineAnimationLayerHeaderLayout.HandleOnly));
        return header;
    }

    private static InlineAnimationLayerHeader FindHeader(TimelineTestHost host)
    {
        return host.View.GetVisualDescendants().OfType<InlineAnimationLayerHeader>().Single();
    }

    private static void ShowMenu(Border handle, string itemText)
    {
        var menu = (FAMenuFlyout)handle.ContextFlyout!;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);
        FAMenuFlyoutItem item = menu
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(candidate => candidate.IsVisible && candidate.Text == itemText);
        HeadlessTestHelpers.Click(item, move: true);
        HeadlessTestHelpers.Render(2);
    }
}
