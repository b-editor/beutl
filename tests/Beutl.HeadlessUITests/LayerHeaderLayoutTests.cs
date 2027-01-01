using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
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
    public async Task Escape_puts_the_name_of_a_layer_back()
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync("layer-header-escape", MediaTime.FromSeconds(10), []);
        LayerHeader header = host.View.GetVisualDescendants().OfType<LayerHeader>()
            .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
        var model = (LayerHeaderViewModel)header.DataContext!;
        model.Rename("Titles");
        HeadlessTestHelpers.Render(2);
        TextBox name = header.FindControl<TextBox>("NameTextBox")!;
        name.Focus();
        name.Text = "Typo";

        host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        host.View.FindControl<Panel>("TimelinePanel")!.Focus();
        HeadlessTestHelpers.Render(2);

        Assert.That((model.Name.Value, name.Text), Is.EqualTo(("Titles", "Titles")));
    }

    [AvaloniaTest]
    [TestCase(275)]
    [TestCase(14)]
    public async Task The_rename_key_renames_the_layer_whose_handle_was_clicked(double width)
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync("layer-header-rename", MediaTime.FromSeconds(10), []);
        host.View.FindControl<Grid>("grid")!.ColumnDefinitions[0].Width = new GridLength(width);
        HeadlessTestHelpers.Render(3);
        LayerHeader header = host.View.GetVisualDescendants().OfType<LayerHeader>()
            .First(h => h.DataContext is LayerHeaderViewModel { Number: 1 });
        var model = (LayerHeaderViewModel)header.DataContext!;
        model.Rename("Titles");
        HeadlessTestHelpers.Render(2);

        HeadlessTestHelpers.Click(header.FindControl<Border>("border")!, move: true);
        host.Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);

        // The name on the header takes the keys where there is room for it, and a flyout with the name otherwise.
        var box = host.Window.FocusManager?.GetFocusedElement() as TextBox;
        Assert.That(box, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(ReferenceEquals(box, header.FindControl<TextBox>("NameTextBox")), Is.EqualTo(width > 200));
            Assert.That(box!.SelectedText, Is.EqualTo("Titles"));
        });
        box!.Text = "Captions";
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(model.Name.Value, Is.EqualTo("Captions"));
    }

    // The narrow header's menu opens the color button's picker, so the color changes in one step and is remembered.
    [AvaloniaTest]
    public async Task A_color_from_the_handle_menu_takes_one_undo_step_and_joins_the_recent_colors()
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync(
            "layer-header-color", MediaTime.FromSeconds(10),
            [new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => new RectShape()))]);
        var palettes = new ColorPaletteService(new ColorPaletteServiceTests.TestPreferences());
        ColorPaletteService.SetService(host.Window, palettes);
        host.View.FindControl<Grid>("grid")!.ColumnDefinitions[0].Width = new GridLength(120);
        HeadlessTestHelpers.Render(3);
        LayerHeader header = host.View.GetVisualDescendants().OfType<LayerHeader>()
            .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
        var model = (LayerHeaderViewModel)header.DataContext!;
        HistoryManager history = ((EditViewModel)host.Model.EditorContext).HistoryManager;
        int undoCount = history.UndoCount;
        Border handle = header.FindControl<Border>("border")!;
        var menu = (FAMenuFlyout)handle.ContextFlyout!;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);

        HeadlessTestHelpers.Click(
            menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "ColorMenuItem"), move: true);
        HeadlessTestHelpers.Render(2);
        DraggablePickerFlyoutPresenter presenter = host.Window.OpenedPopups
            .Select(popup => popup.Child).OfType<DraggablePickerFlyoutPresenter>().Single();
        ((SimpleColorPicker)presenter.Content!).Color = Avalonia.Media.Colors.Teal;
        HeadlessTestHelpers.Render(2);
        HeadlessTestHelpers.Click(presenter.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AcceptButton"));
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(model.Color.Value, Is.EqualTo(Avalonia.Media.Colors.Teal));
            Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
            Assert.That(palettes.RecentColors, Is.EqualTo(new[] { Avalonia.Media.Colors.Teal }));
        });
    }

    [AvaloniaTest]
    [TestCase(200, false)]
    [TestCase(220, false)]
    [TestCase(236, true)]
    [TestCase(275, true)]
    public async Task Timeline_tools_stay_on_one_row_when_the_header_narrows(double width, bool showSearch)
    {
        await TestReset.ResetShellAsync();
        using var host = await TimelineTestHost.CreateAsync("layer-toolbar-layout", MediaTime.FromSeconds(10));
        var grid = host.View.FindControl<Grid>("grid")!;
        grid.ColumnDefinitions[0].Width = new GridLength(width);
        HeadlessTestHelpers.Render(3);

        var toolbar = host.View.FindControl<Control>("ToolBar")!;
        var ruler = host.View.FindControl<Control>("RulerBar")!;
        Assert.Multiple(() =>
        {
            Assert.That(toolbar.IsVisible, Is.True);
            Assert.That(toolbar.Bounds.Height, Is.LessThanOrEqualTo(ruler.Bounds.Height));
            Assert.That(host.View.FindControl<Button>("SearchMarkersButton")!.IsVisible, Is.EqualTo(showSearch));
        });

        if (width != 200) return;

        // At the compact width, search still opens from the ruler.
        var scale = host.View.FindControl<Control>("Scale")!;
        var menu = (FAMenuFlyout)scale.ContextFlyout!;
        menu.ShowAt(scale);
        HeadlessTestHelpers.Render(3);
        var searchItem = menu.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Text == Beutl.Language.Strings.MarkerSearch_Title);
        HeadlessTestHelpers.Click(searchItem, move: true);
        HeadlessTestHelpers.Render(4);
        Assert.That(host.Window.OpenedPopups.Any(popup =>
            popup.Child?.GetVisualDescendants().OfType<TextBox>().Any(box => box.Name == "MarkerSearchBox") == true),
            Is.True);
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
