using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// A group is a box on the timeline: its bar, and below it the rows of what is in it.
[TestFixture]
public sealed partial class TimelineGroupTests
{
    private const double RowHeight = 25;

    // A scene with "group" on row 1 from 1 to 4 seconds, "first" and "second" in it, and "other" on row 5.
    private static async Task<TimelineTestHost> CreateAsync(int rows = 2)
    {
        TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "timeline-group",
            MediaTime.FromSeconds(20),
            width: 1300
        );
        Add(host, "group", 1, 1, 4, new DrawableGroup()).Objects.OfType<PortalObject>().Single().Count.Value = rows;
        Add(host, "first", 2, 1, 4);
        Add(host, "second", 3, 2, 3);
        Add(host, "other", 5, 2, 4);
        host.Model.EditorContext.GetRequiredService<HistoryManager>().Commit("Setup");
        HeadlessTestHelpers.Render(4);
        return host;
    }

    private static Element Add(
        TimelineTestHost host,
        string name,
        int row,
        double start,
        double end,
        Drawable? content = null
    )
    {
        Element element = ElementDescriptionMaterializer.CreateElement(
            content ?? new RectShape(),
            name,
            MediaTime.FromSeconds(start),
            MediaTime.FromSeconds(end - start),
            row,
            position: null
        );
        element.Uri = ElementFileNaming.GetUri(host.Scene.Uri!, element.Id.Value);
        host.Scene.Children.Add(element);
        return element;
    }

    private static Element Find(TimelineTestHost host, string name) =>
        host.Scene.Children.Single(element => element.Name.Value == name);

    private static int RowsOf(TimelineTestHost host) =>
        Find(host, "group").Objects.OfType<PortalObject>().Single().Count.Value;

    private static ElementView View(TimelineTestHost host, string name) =>
        host
            .View.GetVisualDescendants()
            .OfType<ElementView>()
            .Single(view => (view.DataContext as ElementViewModel)?.Model.Name.Value == name);

    private static T Part<T>(ElementView view, string name)
        where T : Control => view.FindControl<T>(name)!;

    private static ElementScopeView Box(TimelineTestHost host) =>
        host.View.GetVisualDescendants().OfType<ElementScopeView>().Single();

    private static string? Hint(TimelineTestHost host) =>
        host.View.FindControl<TimelineOverlay>("overlay")!.DragHint?.Text;

    // Drags the element by its middle, or by the time given. The caller releases it, with the point that this gives.
    private static AvaPoint Drag(TimelineTestHost host, string name, double seconds, double rows, double? at = null)
    {
        ElementView view = View(host, name);
        AvaPoint from = at is { } time
            ? view
                .border.TranslatePoint(
                    new AvaPoint(
                        (MediaTime.FromSeconds(time) - Find(host, name).Start.Value).TimeToPixel(1),
                        view.border.Bounds.Height / 2
                    ),
                    host.Window
                )!
                .Value
            : HeadlessTestHelpers.Center(view.border, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, view, from);
        host.Window.MouseMove(from);
        host.Window.MouseDown(from, MouseButton.Left);
        var to = from + new AvaPoint(MediaTime.FromSeconds(seconds).TimeToPixel(1), rows * RowHeight);
        host.Window.MouseMove(from + ((to - from) / 2), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render(3);
        return to;
    }

    [AvaloniaTest]
    public async Task The_box_covers_the_rows_of_the_group()
    {
        using TimelineTestHost host = await CreateAsync();
        ElementView bar = View(host, "group");
        ElementScopeView box = Box(host);

        Assert.Multiple(() =>
        {
            Assert.That(box.Margin.Top, Is.EqualTo(RowHeight));
            Assert.That(box.Height, Is.EqualTo(3 * RowHeight), "the bar's own row and the two below it");
            Assert.That(box.Width, Is.EqualTo(MediaTime.FromSeconds(3).TimeToPixel(1)));
            Assert.That(
                Part<TextBlock>(bar, "textBlock").FontWeight,
                Is.EqualTo(Part<TextBlock>(View(host, "first"), "textBlock").FontWeight)
            );
            Assert.That(Part<Control>(bar, "groupIcon").IsVisible, Is.False, "a group of pictures needs no icon");
            Assert.That(
                host.Model.LayerHeaders.Take(6).Select(header => header.IsInGroup.Value),
                Is.EqualTo(new[] { false, false, true, true, false, false })
            );
        });

        Find(host, "second").ZIndex.Value = 4;
        Find(host, "group").Objects.OfType<PortalObject>().Single().Count.Value = 1;
        HeadlessTestHelpers.Render(4);
        Assert.That(box.Height, Is.EqualTo(2 * RowHeight));
        Assert.That(host.Model.LayerHeaders[3].IsInGroup.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task An_element_dragged_below_the_content_goes_into_the_group()
    {
        using TimelineTestHost host = await CreateAsync();
        HistoryManager history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        int undoCount = history.UndoCount;

        AvaPoint at = Drag(host, "other", 0, -1);
        Assert.Multiple(() =>
        {
            Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_PutInto, "group")));
            Assert.That(Box(host).Height, Is.EqualTo(4 * RowHeight), "the box makes room at once");
            Assert.That(RowsOf(host), Is.EqualTo(2), "but nothing is written before the release");
        });
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineGroupTests), "drag-in");

        host.Window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(Hint(host), Is.Null);
            Assert.That(Find(host, "other").ZIndex.Value, Is.EqualTo(4));
            Assert.That(RowsOf(host), Is.EqualTo(3));
            Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
        });

        history.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(Box(host).Height, Is.EqualTo(3 * RowHeight));
        Assert.That(Find(host, "other").ZIndex.Value, Is.EqualTo(5));
    }

    [AvaloniaTest]
    public async Task An_element_dropped_on_another_in_the_box_gets_a_row_of_its_own()
    {
        using TimelineTestHost host = await CreateAsync();
        HistoryManager history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        int undoCount = history.UndoCount;

        // "second" is there from 2 to 3 seconds.
        AvaPoint at = Drag(host, "other", 0.5, -2);
        Assert.Multiple(() =>
        {
            Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_PutInto, "group")));
            Assert.That(
                Part<TimeOutsideHatching>(View(host, "other"), "timeOutsideHatching").Parts,
                Is.EqualTo(new[] { (0.75, 1.0) })
            );
            Assert.That(Find(host, "second").ZIndex.Value, Is.EqualTo(3), "nothing moves before the release");
        });

        Release(host, at);
        Assert.Multiple(() =>
        {
            Assert.That(
                (Find(host, "other").ZIndex.Value, Find(host, "other").Start.Value.ToSeconds()),
                Is.EqualTo((3, 2.5)),
                "where it was dropped"
            );
            Assert.That(Find(host, "second").ZIndex.Value, Is.EqualTo(4));
            Assert.That(RowsOf(host), Is.EqualTo(3));
            Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
        });

        // Along its row it stops beside what is there, and is hatched where the pointer has it.
        Find(host, "second").ZIndex.Value = 3;
        Find(host, "second").Start.Value = MediaTime.FromSeconds(1);
        HeadlessTestHelpers.Render(4);
        at = Drag(host, "other", -1, 0);
        Assert.That(Part<TimeOutsideHatching>(View(host, "other"), "timeOutsideHatching").Parts, Is.Empty);
        Release(host, at);
        Assert.That(
            (Find(host, "other").ZIndex.Value, Find(host, "other").Start.Value.ToSeconds()),
            Is.EqualTo((3, 2))
        );
    }

    [AvaloniaTest]
    public async Task An_element_dragged_off_the_last_row_leaves_the_group()
    {
        using TimelineTestHost host = await CreateAsync();

        AvaPoint at = Drag(host, "second", 0, 1);
        Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_TakeOutOf, "group")));
        Assert.That(Box(host).Height, Is.EqualTo(2 * RowHeight));

        host.Window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Settle();
        Assert.That(RowsOf(host), Is.EqualTo(1));
        Assert.That(Find(host, "second").ZIndex.Value, Is.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task Escape_puts_the_box_back()
    {
        using TimelineTestHost host = await CreateAsync();
        AvaPoint at = Drag(host, "other", 0, -1);

        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        HeadlessTestHelpers.Settle();
        host.Window.MouseUp(at, MouseButton.Left);

        Assert.That(Hint(host), Is.Null);
        Assert.That(Box(host).Height, Is.EqualTo(3 * RowHeight));
        Assert.That(RowsOf(host), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task The_bar_takes_the_content_along()
    {
        using TimelineTestHost host = await CreateAsync();
        AvaPoint at = Drag(host, "group", 1, 0);
        Assert.That(View(host, "second").border.Margin.Left, Is.EqualTo(MediaTime.FromSeconds(3).TimeToPixel(1)));

        host.Window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Settle();
        Assert.That(
            new[] { "group", "first", "second", "other" }.Select(name => Find(host, name).Start.Value.ToSeconds()),
            Is.EqualTo(new[] { 2, 2, 3, 2 })
        );
    }

    [AvaloniaTest]
    public async Task The_part_outside_the_time_of_the_group_is_hatched()
    {
        using TimelineTestHost host = await CreateAsync();
        TimeOutsideHatching hatching = Part<TimeOutsideHatching>(View(host, "second"), "timeOutsideHatching");
        Assert.That(hatching.IsVisible, Is.False);

        Find(host, "second").Length.Value = MediaTime.FromSeconds(4);
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(hatching.Parts, Is.EqualTo(new[] { (0.5, 1.0) }));
            Assert.That(hatching.HitTest(new AvaPoint(hatching.Bounds.Width * 0.75, 5)), Is.True);
            Assert.That(hatching.HitTest(new AvaPoint(hatching.Bounds.Width * 0.25, 5)), Is.False);
            Assert.That(ToolTip.GetTip(hatching), Is.EqualTo(Strings.Group_TimeOutside));
            Assert.That(Part<Border>(View(host, "second"), "namePlate").Background, Is.Null);
        });

        // The name of one that starts before the group stands on its color.
        Find(host, "second").Start.Value = MediaTime.Zero;
        HeadlessTestHelpers.Render(4);
        Assert.That(hatching.Parts, Is.EqualTo(new[] { (0.0, 0.25) }));
        Assert.That(Part<Border>(View(host, "second"), "namePlate").Background, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task An_empty_group_has_a_row_to_drop_on()
    {
        using TimelineTestHost host = await CreateAsync(rows: 0);
        host.Scene.Children.Remove(Find(host, "first"));
        HeadlessTestHelpers.Render(4);
        bool ShowsMessage() =>
            host
                .View.GetVisualDescendants()
                .OfType<ElementScopeView>()
                .Any(box => box.Children.OfType<TextBlock>().Single().IsEffectivelyVisible);

        Assert.Multiple(() =>
        {
            Assert.That(Box(host).Height, Is.EqualTo(2 * RowHeight));
            Assert.That(Box(host).Children.OfType<Rectangle>().Single().StrokeDashArray, Is.Not.Null);
            Assert.That(ShowsMessage(), Is.True);
            Assert.That(
                Part<Control>(View(host, "group"), "flowInputWarningIcon").IsVisible,
                Is.False,
                "the box says what to do"
            );
        });

        // What comes before the portal fills the group, unless the portal drops it.
        Element group = Find(host, "group");
        var before = new EllipseShape();
        group.InsertObject(0, before);
        HeadlessTestHelpers.Render(4);
        Assert.That(ShowsMessage(), Is.False);
        group.Objects.OfType<PortalObject>().Single().Clear.Value = true;
        HeadlessTestHelpers.Render(4);
        Assert.That(ShowsMessage(), Is.True);
        group.RemoveObject(before);
        group.Objects.OfType<PortalObject>().Single().Clear.Value = false;
        HeadlessTestHelpers.Render(4);

        // From the library too.
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(EllipseShape))));
        var at = new AvaPoint(MediaTime.FromSeconds(2).TimeToPixel(1), (2 * RowHeight) + 5);
        host.Timeline.RaiseEvent(
            new DragEventArgs(DragDrop.DragOverEvent, transfer, host.Timeline, at, KeyModifiers.None)
        );
        HeadlessTestHelpers.Render(3);
        Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_PutInto, "group")));
        Assert.That(ShowsMessage(), Is.False);

        host.Timeline.RaiseEvent(
            new DragEventArgs(DragDrop.DragLeaveEvent, transfer, host.Timeline, at, KeyModifiers.None)
        );
        HeadlessTestHelpers.Render(3);
        Assert.That(Hint(host), Is.Null);

        host.Timeline.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, host.Timeline, at, KeyModifiers.None));
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            host.Scene.Children.Any(element => element.Objects.OfType<EllipseShape>().Any())
        );
        HeadlessTestHelpers.Settle();
        Assert.That(RowsOf(host), Is.EqualTo(1));
        Assert.That(ShowsMessage(), Is.False);
    }

    [AvaloniaTest]
    public async Task Rows_to_spare_go_with_one_click()
    {
        using TimelineTestHost host = await CreateAsync(rows: 3);
        ElementScopeView box = Box(host);
        Button fit = box.Children.OfType<Button>().Single();
        Assert.That(fit.IsVisible, Is.False, "the group is not selected");

        host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, "group"))!);
        HeadlessTestHelpers.Render(4);
        Assert.That(fit.IsVisible, Is.True);
        Assert.That(fit.Bounds.Top, Is.GreaterThanOrEqualTo(3 * RowHeight), "below the content");
        TimelineTestHost.WaitForHitTest(host.Window, fit, HeadlessTestHelpers.Center(fit, host.Window));
        HeadlessTestHelpers.Click(fit, move: true);
        HeadlessTestHelpers.Settle();

        Assert.That(RowsOf(host), Is.EqualTo(2));
        Assert.That(fit.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task An_empty_group_has_its_button_below_the_row_to_drop_on()
    {
        using TimelineTestHost host = await CreateAsync(rows: 3);
        host.Scene.Children.Remove(Find(host, "first"));
        host.Scene.Children.Remove(Find(host, "second"));
        host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, "group"))!);
        HeadlessTestHelpers.Render(4);
        Control message = Box(host).Children.OfType<TextBlock>().Single();
        Button fit = Box(host).Children.OfType<Button>().Single();
        Assert.That((message.IsVisible, fit.IsVisible), Is.EqualTo((true, true)));
        Assert.That(message.Bounds.Top, Is.GreaterThanOrEqualTo(RowHeight));
        Assert.That(message.Bounds.Bottom, Is.LessThanOrEqualTo(2 * RowHeight));
        Assert.That(fit.Bounds.Top, Is.GreaterThanOrEqualTo(2 * RowHeight));

        HeadlessTestHelpers.Click(fit, move: true);
        HeadlessTestHelpers.Settle();
        Assert.That(Box(host).Height, Is.EqualTo(2 * RowHeight));
        Assert.That(Box(host).Children.OfType<Button>().Single().IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task A_locked_group_dims_its_content_and_shows_the_lock_once()
    {
        using TimelineTestHost host = await CreateAsync();
        Find(host, "group").IsLocked.Value = true;
        await HeadlessTestHelpers.WaitUntilAsync(() => View(host, "second").border.Opacity < 0.601);

        Assert.Multiple(() =>
        {
            foreach (string name in new[] { "group", "first", "second" })
                Assert.That(View(host, name).border.Opacity, Is.EqualTo(0.6).Within(0.001), name);
            Assert.That(View(host, "other").border.Opacity, Is.EqualTo(1));
            Assert.That(Box(host).Opacity, Is.EqualTo(0.6));
            Assert.That(Part<Control>(View(host, "group"), "lockIcon").IsVisible, Is.True);
            Assert.That(Part<Control>(View(host, "first"), "lockIcon").IsVisible, Is.False);
            Assert.That(host.Model.GetViewModelFor(Find(host, "first"))!.IsEditable.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_keys_make_a_group_and_take_it_apart()
    {
        using TimelineTestHost host = await CreateAsync();
        TestShell.MainViewModel.ContextCommandManager!.Attach(host.View, TimelineTabExtension.Instance);
        host.Model.ClearSelected();
        host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, "other"))!);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.View.Focus(), Is.True);

        // The keys of this machine: a Mac has others than the test platform.
        void Press(string commandId)
        {
            KeyGesture gesture = GetCommandGestureExtension.GetKeyGesture(typeof(TimelineTabExtension), commandId)!;
            var modifiers = (RawInputModifiers)(int)gesture.KeyModifiers;
            host.Window.KeyPress(gesture.Key, modifiers, PhysicalKey.G, null);
            host.Window.KeyRelease(gesture.Key, modifiers, PhysicalKey.G, null);
            HeadlessTestHelpers.Settle();
        }

        Press("timeline.group");
        ElementViewModel made = host.Model.SelectedElements.Single();
        Assert.That(made.IsGroup.Value, Is.True);
        Assert.That(made.Model.ZIndex.Value, Is.EqualTo(4), "on the free row above");

        Press("timeline.ungroup");
        Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(Find(host, "other")));
        Assert.That(host.Scene.Children, Has.Count.EqualTo(4));
    }
}
