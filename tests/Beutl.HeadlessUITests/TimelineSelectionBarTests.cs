using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// The bar at the bottom of the timeline while several elements are selected.
[TestFixture]
public sealed class TimelineSelectionBarTests
{
    // "a" from 1 to 3 seconds on row 1, "b" from 2 to 5 on row 2 and "c" from 4 to 6 on row 3.
    private static async Task<TimelineTestHost> CreateAsync(double width = 1100)
    {
        TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "selection-bar",
            MediaTime.FromSeconds(20),
            width: width
        );
        Add(host, "a", 1, 1, 3);
        Add(host, "b", 2, 2, 5);
        Add(host, "c", 3, 4, 6);
        History(host).Commit("Setup");
        HeadlessTestHelpers.Render(4);
        return host;
    }

    private static void Add(TimelineTestHost host, string name, int row, double start, double end)
    {
        Element element = ElementDescriptionMaterializer.CreateElement(
            new RectShape(),
            name,
            MediaTime.FromSeconds(start),
            MediaTime.FromSeconds(end - start),
            row,
            position: null
        );
        element.Uri = ElementFileNaming.GetUri(host.Scene.Uri!, element.Id.Value);
        host.Scene.Children.Add(element);
    }

    private static HistoryManager History(TimelineTestHost host) =>
        host.Model.EditorContext.GetRequiredService<HistoryManager>();

    private static Element Find(TimelineTestHost host, string name) =>
        host.Scene.Children.Single(element => element.Name.Value == name);

    private static void Select(TimelineTestHost host, params string[] names)
    {
        host.Model.ClearSelected();
        foreach (string name in names)
            host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, name))!);
    }

    private static T Part<T>(TimelineTestHost host, string name)
        where T : Control => host.View.FindControl<TimelineSelectionBar>("selectionBar")!.FindControl<T>(name)!;

    private static bool IsShown(TimelineTestHost host) =>
        Part<Border>(host, "card") is { IsVisible: true, IsHitTestVisible: true };

    // Until the bar has come or gone.
    private static async Task RestAsync()
    {
        for (int i = 0; i < 25; i++)
        {
            HeadlessTestHelpers.Render();
            await Task.Delay(20);
        }
    }

    private static string Places(TimelineTestHost host) =>
        string.Join(
            " ",
            host.Scene.Children.OrderBy(element => element.Name.Value)
                .Select(element => $"{element.Name.Value}:{element.Start.Value.ToSeconds():0.##}")
        );

    [AvaloniaTest]
    public async Task The_bar_is_there_while_several_elements_are_selected()
    {
        using TimelineTestHost host = await CreateAsync();
        Assert.That(IsShown(host), Is.False);

        Select(host, "a");
        await RestAsync();
        Assert.That(IsShown(host), Is.False, "one element has its own menu");

        Select(host, "a", "b", "c");
        await RestAsync();
        Assert.That(IsShown(host), Is.True);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineSelectionBarTests), "bar");

        host.Model.ClearSelected();
        await RestAsync();
        Assert.That(IsShown(host), Is.False);
    }

    [AvaloniaTest]
    public async Task Group_puts_the_selected_elements_into_a_group_and_the_bar_leaves()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b");
        await RestAsync();

        HeadlessTestHelpers.Click(Part<Button>(host, "groupButton"));
        await RestAsync();
        Element group = host.Scene.GroupElements.Single().Element;
        Assert.Multiple(() =>
        {
            Assert.That(
                host.Scene.GroupElements.Single().GetMembers(host.Scene),
                Is.EquivalentTo(new[] { Find(host, "a"), Find(host, "b") })
            );
            Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(group));
            Assert.That(IsShown(host), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Align_lines_the_elements_up_in_time_in_one_step()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b", "c");
        await RestAsync();
        int undoCount = History(host).UndoCount;

        var menu = (FAMenuFlyout)Part<Button>(host, "alignButton").Flyout!;
        string[] expected = ["a:1 b:1 c:1", "a:4 b:3 c:4", "a:0 b:0 c:0", "a:1 b:3 c:6"];
        Assert.That(menu.Items, Has.Count.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++)
        {
            ((FAMenuFlyoutItem)menu.Items[i]!).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(2);
            Assert.That(Places(host), Is.EqualTo(expected[i]));
            Assert.That(History(host).UndoCount, Is.EqualTo(undoCount + 1));
            History(host).Undo();
            HeadlessTestHelpers.Render(2);
        }
    }

    [AvaloniaTest]
    public async Task Duplicate_and_delete_act_on_all_of_them()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b");
        await RestAsync();
        HeadlessTestHelpers.Click(Part<Button>(host, "duplicateButton"));
        HeadlessTestHelpers.Settle();
        Assert.That(host.Scene.Children, Has.Count.EqualTo(5));

        History(host).Undo();
        Select(host, "a", "b");
        await RestAsync();
        HeadlessTestHelpers.Click(Part<Button>(host, "deleteButton"));
        HeadlessTestHelpers.Settle();
        Assert.That(host.Scene.Children.Select(element => element.Name.Value), Is.EqualTo(new[] { "c" }));
    }

    [AvaloniaTest]
    public async Task The_bar_leaves_while_the_pointer_drags_the_elements()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b");
        await RestAsync();
        ElementView view = host
            .View.GetVisualDescendants()
            .OfType<ElementView>()
            .Single(view => (view.DataContext as ElementViewModel)?.Model.Name.Value == "a");
        AvaPoint from = HeadlessTestHelpers.Center(view.border, host.Window);
        host.Window.MouseMove(from);
        host.Window.MouseDown(from, MouseButton.Left);
        host.Window.MouseMove(from + new AvaPoint(2, 0), RawInputModifiers.LeftMouseButton);
        await RestAsync();
        Assert.That(IsShown(host), Is.True, "a press that has not moved yet can still be a click");

        host.Window.MouseMove(from + new AvaPoint(40, 0), RawInputModifiers.LeftMouseButton);
        await RestAsync();
        Assert.That(IsShown(host), Is.False);

        host.Window.MouseUp(from + new AvaPoint(40, 0), MouseButton.Left);
        await RestAsync();
        Assert.That(IsShown(host), Is.True);
    }

    [AvaloniaTest]
    public async Task The_bar_leaves_while_something_is_dragged_in()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b");
        await RestAsync();
        Control panel = host.View.FindControl<Control>("TimelinePanel")!;
        using var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText("Something from another program"));

        foreach (RoutedEvent<DragEventArgs> end in new[] { DragDrop.DragLeaveEvent, DragDrop.DropEvent })
        {
            Drag(DragDrop.DragOverEvent);
            await RestAsync();
            Assert.That(IsShown(host), Is.False);

            Drag(end);
            await RestAsync();
            Assert.That(IsShown(host), Is.True, end.Name);
        }

        void Drag(RoutedEvent<DragEventArgs> kind) =>
            panel.RaiseEvent(new DragEventArgs(kind, data, panel, new AvaPoint(300, 60), KeyModifiers.None));
    }

    [AvaloniaTest]
    public async Task Elements_whose_files_recovery_keeps_can_only_be_deleted()
    {
        using TimelineTestHost host = await CreateAsync();
        foreach (string name in new[] { "a", "b" })
            Find(host, name).SuppressedStorageSource = new SuppressedStorageSource(
                [],
                Find(host, name).Uri!,
                HasNonFallbackIncidents: true
            );
        Select(host, "a", "b");
        await RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Part<Button>(host, "alignButton").IsEnabled, Is.False);
            Assert.That(Part<Button>(host, "deleteButton").IsEnabled, Is.True);
        });

        HeadlessTestHelpers.Click(Part<Button>(host, "deleteButton"));
        HeadlessTestHelpers.Settle();
        Assert.That(host.Scene.Children.Select(element => element.Name.Value), Is.EqualTo(new[] { "c" }));
    }

    [AvaloniaTest]
    public async Task Locked_elements_leave_nothing_to_do_and_a_narrow_timeline_leaves_the_texts_out()
    {
        using TimelineTestHost host = await CreateAsync();
        Select(host, "a", "b");
        await RestAsync();
        Assert.That(Part<Button>(host, "alignButton").IsEnabled, Is.True);
        double wide = Part<Border>(host, "card").Bounds.Width;

        Find(host, "a").IsLocked.Value = true;
        Find(host, "b").IsLocked.Value = true;
        await RestAsync();
        Assert.That(
            new[] { "groupButton", "alignButton", "deleteButton" }.Select(name => Part<Button>(host, name).IsEnabled),
            Is.All.False
        );

        host.Window.Width = 275 + wide - 20;
        await RestAsync();
        Border card = Part<Border>(host, "card");
        Assert.Multiple(() =>
        {
            Assert.That(card.Bounds.Width, Is.LessThan(wide - 40));
            Assert.That(
                card.Bounds.Width,
                Is.LessThanOrEqualTo(host.View.FindControl<TimelineSelectionBar>("selectionBar")!.Bounds.Width)
            );
            Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Select(text => text.IsVisible), Is.All.False);
        });

        host.Window.Width = 1100;
        await RestAsync();
        Assert.That(card.Bounds.Width, Is.EqualTo(wide), "the texts come back with the room");
    }
}
