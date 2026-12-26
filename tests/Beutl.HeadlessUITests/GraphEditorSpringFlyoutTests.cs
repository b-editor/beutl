using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Controls.Primitives;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class GraphEditorSpringFlyoutTests
{
    [AvaloniaTest]
    [TestCase("Button")]
    [TestCase("ContextMenu")]
    public async Task Spring_picker_applies_parameters_as_one_undo(string source)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var spring = SetupSpring(graph);
        int undo = graph.Model.HistoryManager.UndoCount;
        var flyout = OpenSpringFlyout(graph, source);
        Assert.That(flyout.Popup.PlacementTarget, Is.SameAs(graph.View.FindControl<Button>("SpringButton")));
        var presenter = (DraggablePickerFlyoutPresenter)flyout.Popup.Child!;
        var numbers = presenter.GetVisualDescendants().OfType<NumericUpDown>().ToDictionary(x => x.Name!);
        Assert.That(
            presenter.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text),
            Does.Contain(Strings.GraphSpring)
        );
        Assert.Multiple(() =>
        {
            Assert.That(numbers, Has.Count.EqualTo(4));
            Assert.That(numbers["Mass"].Value, Is.EqualTo(1m));
            Assert.That(numbers["Stiffness"].Value, Is.EqualTo(100m));
            Assert.That(numbers["Damping"].Value, Is.EqualTo(10m));
            Assert.That(numbers["InitialVelocity"].Value, Is.EqualTo(0m));
        });

        numbers["Mass"].Value = 2;
        numbers["Stiffness"].Value = 250;
        numbers["Damping"].Value = 5;
        numbers["InitialVelocity"].Value = 1.5m;
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(graph.Second.Easing.Value, Is.SameAs(spring));
            Assert.That(spring.Mass, Is.EqualTo(2f), "Editing the picker must update the curve immediately.");
            Assert.That(spring.Stiffness, Is.EqualTo(250f));
            Assert.That(spring.Damping, Is.EqualTo(5f));
            Assert.That(spring.InitialVelocity, Is.EqualTo(1.5f));
            Assert.That(graph.Model.HistoryManager.IsEditing, Is.True, "The preview holds an edit session.");
        });
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(GraphEditorSpringFlyoutTests), "graph-spring-flyout");

        PickerButton(flyout, "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(graph.View.SpringFlyout, Is.Null);
            Assert.That(
                (spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity),
                Is.EqualTo((2f, 250f, 5f, 1.5f))
            );
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        });

        Assert.That(graph.Model.HistoryManager.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(
                (spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity),
                Is.EqualTo((1f, 100f, 10f, 0f))
            );
            Assert.That(graph.Second.Easing.Value, Is.SameAs(spring));
        });

        Assert.That(graph.Model.HistoryManager.Redo(), Is.True);
        Assert.That(
            (spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity),
            Is.EqualTo((2f, 250f, 5f, 1.5f))
        );
    }

    [AvaloniaTest]
    [TestCase("DismissButton")]
    [TestCase("Escape")]
    public async Task Spring_picker_dismissal_discards_edits(string dismiss)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var spring = SetupSpring(graph);
        int undo = graph.Model.HistoryManager.UndoCount;
        var flyout = OpenSpringFlyout(graph, "Button");
        var presenter = (DraggablePickerFlyoutPresenter)flyout.Popup.Child!;
        presenter.GetVisualDescendants().OfType<NumericUpDown>().Single(x => x.Name == "Mass").Value = 3;
        presenter.GetVisualDescendants().OfType<NumericUpDown>().Single(x => x.Name == "Stiffness").Value = 300;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(spring.Mass, Is.EqualTo(3f));
            Assert.That(graph.Model.HistoryManager.IsEditing, Is.True);
        });

        if (dismiss == "DismissButton")
            PickerButton(flyout, "DismissButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else
        {
            graph.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            graph.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        }
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(graph.View.SpringFlyout, Is.Null);
            Assert.That(
                (spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity),
                Is.EqualTo((1f, 100f, 10f, 0f))
            );
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.Model.HistoryManager.IsEditing, Is.False);
            Assert.That(graph.Model.HistoryManager.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Spring_entry_points_are_enabled_only_for_a_spring_selection()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        SetupSpring(graph);
        var button = graph.View.FindControl<Button>("SpringButton")!;

        Assert.Multiple(() =>
        {
            Assert.That(graph.Model.CanEditSpringSelection.Value, Is.True);
            Assert.That(button.IsEnabled, Is.True);
            Assert.That(MenuItemEnabled(graph), Is.True);
        });

        graph.Model.SelectedView.Value!.SetSelection([graph.First]);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(
                graph.Model.CanEditSpringSelection.Value,
                Is.False,
                "The first key's linear easing has no spring parameters to edit."
            );
            Assert.That(button.IsEnabled, Is.False);
            Assert.That(MenuItemEnabled(graph), Is.False);
        });

        graph.Model.SelectedView.Value!.SetSelection([graph.Second]);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(graph.Model.CanEditSpringSelection.Value, Is.True);
            Assert.That(button.IsEnabled, Is.True);
            Assert.That(MenuItemEnabled(graph), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Value_graph_scroll_extent_includes_spring_overshoot()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var spring = new SpringEasing(1f, 100f, 0f, 0f);
        graph.Second.Easing.Value = spring;
        graph.Model.RefreshVerticalRange();
        GraphEditorViewViewModel channel = graph.Model.SelectedView.Value!;
        double min = 0,
            max = 0;
        channel.GetVerticalRange(ref min, ref max);
        GraphEditorKeyFrameViewModel last = channel.KeyFrames.Single(x => x.Model == graph.Second);
        double maxEased = Enumerable.Range(0, 129).Max(i => spring.Ease(i / 128f));
        double expected = last.StartY.Value + maxEased * (last.EndY.Value - last.StartY.Value);

        Assert.Multiple(() =>
        {
            Assert.That(maxEased, Is.GreaterThan(1.5), "The undamped spring overshoots the segment.");
            Assert.That(max, Is.GreaterThanOrEqualTo(expected - 1e-6));
            Assert.That(graph.Model.MinHeight.Value, Is.GreaterThan(expected + graph.Model.Padding));
        });
    }

    [AvaloniaTest]
    public async Task Spring_range_uses_conservative_bounds_for_both_graph_modes_and_decreasing_segments()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.First.Value.Value = 0;
        graph.Second.Value.Value = 1000;
        graph.Model.ScaleY.Value = 1;
        var spring = new SpringEasing(1f, 646809f, 0f, 0f);
        graph.Second.Easing.Value = spring;
        Assert.That(spring.TryGetOutputRange(out float easeMin, out float easeMax), Is.True);
        GraphEditorViewViewModel channel = graph.Model.SelectedView.Value!;

        double min = 0,
            max = 0;
        channel.GetGraphRange(ref min, ref max);
        double verticalMin = 0,
            verticalMax = 0;
        channel.GetVerticalRange(ref verticalMin, ref verticalMax);
        Assert.Multiple(() =>
        {
            Assert.That(max, Is.GreaterThanOrEqualTo(1000d * easeMax - 1e-6));
            Assert.That(verticalMax, Is.GreaterThanOrEqualTo(1000d * easeMax - 1e-6));
            Assert.That(min, Is.LessThanOrEqualTo(1000d * easeMin + 1e-6));
            Assert.That(verticalMin, Is.LessThanOrEqualTo(1000d * easeMin + 1e-6));
        });

        graph.First.Value.Value = 1000;
        graph.Second.Value.Value = 0;
        HeadlessTestHelpers.Settle();
        double decreasingMin = 0,
            decreasingMax = 0;
        channel.GetGraphRange(ref decreasingMin, ref decreasingMax);
        double verticalDecreasingMin = 0,
            verticalDecreasingMax = 0;
        channel.GetVerticalRange(ref verticalDecreasingMin, ref verticalDecreasingMax);
        Assert.Multiple(() =>
        {
            Assert.That(decreasingMin, Is.LessThanOrEqualTo(1000d - 1000d * easeMax + 1e-6));
            Assert.That(verticalDecreasingMin, Is.LessThanOrEqualTo(1000d - 1000d * easeMax + 1e-6));
            Assert.That(decreasingMax, Is.GreaterThanOrEqualTo(1000d - 1000d * easeMin - 1e-6));
            Assert.That(verticalDecreasingMax, Is.GreaterThanOrEqualTo(1000d - 1000d * easeMin - 1e-6));
        });
    }

    [AvaloniaTest]
    public async Task Undo_of_an_in_place_spring_edit_refreshes_the_vertical_range()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var spring = new SpringEasing(1f, 100f, 0f, 0f);
        graph.Second.Easing.Value = spring;
        graph.Model.HistoryManager.Commit();
        graph.Model.RefreshVerticalRange();
        double overshootRange = graph.Model.MinHeight.Value;
        KeyFrameSpringFlyout flyout = OpenSpringFlyout(graph, "Button");
        var presenter = (DraggablePickerFlyoutPresenter)flyout.Popup.Child!;
        presenter.GetVisualDescendants().OfType<NumericUpDown>().Single(x => x.Name == "Damping").Value = 100;
        HeadlessTestHelpers.Render(3);
        PickerButton(flyout, "AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        double dampedRange = graph.Model.MinHeight.Value;
        Assert.That(dampedRange, Is.LessThan(overshootRange));

        Assert.That(graph.Model.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(spring.Damping, Is.EqualTo(0f));
            Assert.That(graph.Model.MinHeight.Value, Is.EqualTo(overshootRange).Within(0.5));
        });
    }

    // Menu items bind only while the flyout is shown, so read the item with the menu open.
    private static bool MenuItemEnabled(GraphScope graph)
    {
        graph.BackgroundMenu.ShowAt(graph.View.FindControl<Panel>("graphPanel")!);
        HeadlessTestHelpers.Render();
        try
        {
            return graph.BackgroundMenu.Items.OfType<FAMenuFlyoutItem>().Single(x => Equals(x.Tag, "Spring")).IsEnabled;
        }
        finally
        {
            graph.BackgroundMenu.Hide();
        }
    }

    private static SpringEasing SetupSpring(GraphScope graph)
    {
        var spring = new SpringEasing(1f, 100f, 10f, 0f);
        graph.Second.Easing.Value = spring;
        graph.Model.HistoryManager.Commit();
        return spring;
    }

    private static KeyFrameSpringFlyout OpenSpringFlyout(GraphScope graph, string source)
    {
        if (source == "ContextMenu")
        {
            graph.BackgroundMenu.ShowAt(graph.View.FindControl<Panel>("graphPanel")!);
            HeadlessTestHelpers.Render();
            graph
                .BackgroundMenu.Items.OfType<FAMenuFlyoutItem>()
                .Single(x => Equals(x.Tag, "Spring"))
                .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            graph.BackgroundMenu.Hide();
        }
        else
            graph.View.FindControl<Button>("SpringButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.View.SpringFlyout, Is.Not.Null);
        Assert.That(graph.View.SpringFlyout!.IsOpen, Is.True);
        Assert.That(graph.View.SpringFlyout.Popup.Child, Is.TypeOf<DraggablePickerFlyoutPresenter>());
        return graph.View.SpringFlyout;
    }

    private static Button PickerButton(KeyFrameSpringFlyout flyout, string name) =>
        flyout.Popup.Child!.GetVisualDescendants().OfType<Button>().Single(x => x.Name == name);
}
