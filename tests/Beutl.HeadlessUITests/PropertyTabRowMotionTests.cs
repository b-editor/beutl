using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class PropertyTabRowMotionTests
{
    [AvaloniaTest]
    public async Task Rows_below_an_expander_that_opens_move_down_while_the_list_itself_stays_put()
    {
        var shape = new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 100 },
            FilterEffect = { Value = new FilterEffectGroup { Children = { new Blur() } } },
        };
        var element = new Element
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"row-motion-{Guid.NewGuid():N}.belm")),
            // A second object, so the first one's expander has a whole group below it.
            Objects = { shape, new RectShape() },
        };
        using var tab = new Tab(element);
        ElementPropertyTabView view = tab.View;
        await UntilEveryRowMoves(view);

        // The scroll viewer moves the list as a whole; it must follow the scroll at once.
        ItemsControl groups = view.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "itemsControl");
        Assert.That(ImplicitMotion.GetAnimatesOffset(groups), Is.False);

        FilterEffectEditor filterEditor = view.GetVisualDescendants().OfType<FilterEffectEditor>().First();
        var below = (ContentPresenter)groups.ContainerFromIndex(1)!;
        double before = below.Bounds.Y;

        ((FilterEffectEditorViewModel)filterEditor.DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render();

        // It moved with the animation on, rather than having it turned off for the move.
        Assert.That(below.Bounds.Y, Is.GreaterThan(before));
        Assert.That(ImplicitMotion.IsActive(below), Is.True);

        // The rows the expander shows move too, once they have been drawn in place.
        await UntilEveryRowMoves(view);

        // Closing it shrinks the group at once while the rows below it move up: nothing between them and the
        // viewport may cut them off, but the viewport still clips.
        ((FilterEffectEditorViewModel)filterEditor.DataContext!).IsExpanded.Value = false;
        HeadlessTestHelpers.Render();
        ContentPresenter row = Rows(view)
            .First(r => ItemsControl.ItemsControlFromItemContainer(r) is { Name: "propertiesList" });
        Visual[] between = row.GetVisualAncestors().TakeWhile(v => v is not ScrollContentPresenter).ToArray();
        Assert.That(between.Where(v => v.ClipToBounds), Is.Empty);
        Assert.That(row.FindAncestorOfType<ScrollContentPresenter>()!.ClipToBounds, Is.True);
    }

    // A row that a filter effect list gains, loses or moves: the rows after it and the group below slide to their new
    // places with the list's reveal, rather than jumping. A drag reorder lands at once instead: the rows are already
    // drawn in their new slots when the drop reorders the list. ImplicitMotionTests covers a row that appears going
    // straight to its place.
    [AvaloniaTest]
    public async Task Rows_after_an_added_removed_or_moved_effect_slide_to_their_new_places()
    {
        var effects = new FilterEffectGroup { Children = { new Blur(), new DropShadow(), new InnerShadow() } };
        var element = new Element
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"list-motion-{Guid.NewGuid():N}.belm")),
            Objects =
            {
                new RectShape { FilterEffect = { Value = effects } },
                new RectShape(),
            },
        };
        using var tab = new Tab(element);
        ElementPropertyTabView view = tab.View;
        var window = (Window)TopLevel.GetTopLevel(view)!;
        await UntilEveryRowMoves(view);
        FilterEffectEditor filterEditor = view.GetVisualDescendants().OfType<FilterEffectEditor>().First();
        ((FilterEffectEditorViewModel)filterEditor.DataContext!).IsExpanded.Value = true;
        await UntilEveryRowMoves(view);

        ItemsControl groups = view.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "itemsControl");
        var groupBelow = (ContentPresenter)groups.ContainerFromIndex(1)!;
        ItemsControl list = filterEditor
            .GetVisualDescendants()
            .OfType<ItemsControl>()
            .First(c => ItemsMotion.GetRevealsAddedItems(c) && c.ItemCount == effects.Children.Count);

        // Added between the first and the second.
        (ContentPresenter second, ContentPresenter third) = (Row(list, 1), Row(list, 2));
        (double secondY, double thirdY, double groupY) = (second.Bounds.Y, third.Bounds.Y, groupBelow.Bounds.Y);
        SlowDown(list, groupBelow);
        effects.Children.Insert(1, new Saturate());
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(second.Bounds.Y, Is.GreaterThan(secondY));
            Assert.That(third.Bounds.Y, Is.GreaterThan(thirdY));
            Assert.That(groupBelow.Bounds.Y, Is.GreaterThan(groupY));
            Assert.That(
                new[] { second, third, groupBelow }.All(ImplicitMotion.IsActive),
                "A row below jumped to its place."
            );
        });
        Assert.That(
            await MovesFrom(window, second),
            Is.True,
            "The rows below the added one were drawn in place at once."
        );

        // Removed again.
        (secondY, thirdY, groupY) = (second.Bounds.Y, third.Bounds.Y, groupBelow.Bounds.Y);
        effects.Children.RemoveAt(1);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(second.Bounds.Y, Is.LessThan(secondY));
            Assert.That(third.Bounds.Y, Is.LessThan(thirdY));
            Assert.That(groupBelow.Bounds.Y, Is.LessThan(groupY));
            Assert.That(
                new[] { second, third, groupBelow }.All(ImplicitMotion.IsActive),
                "A row below jumped to its place."
            );
        });
        Assert.That(
            await MovesFrom(window, second),
            Is.True,
            "The rows below the removed one were drawn in place at once."
        );

        // The first moved to the end: the others move up.
        (secondY, thirdY) = (second.Bounds.Y, third.Bounds.Y);
        effects.Children.Move(0, 2);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(Row(list, 0), Is.SameAs(second));
            Assert.That(second.Bounds.Y, Is.LessThan(secondY));
            Assert.That(third.Bounds.Y, Is.LessThan(thirdY));
            Assert.That(new[] { second, third }.All(ImplicitMotion.IsActive), "A row that stayed jumped to its place.");
        });
        Assert.That(await MovesFrom(window, second), Is.True, "The rows a move shifted were drawn in place at once.");

        // Dragged by its handle below the last row, the first effect goes to the end.
        SlowDown(list, groupBelow);
        ContentPresenter dragged = Row(list, 0);
        object draggedEffect = effects.Children[0];
        ToggleButton handle = dragged
            .GetVisualDescendants()
            .OfType<ToggleButton>()
            .First(b => b.Name == "reorderHandle");
        Point press = HeadlessTestHelpers.Center(handle, window);
        Point drop = press + new Vector(0, Row(list, 2).Bounds.Bottom - dragged.Bounds.Top);
        window.MouseMove(press);
        window.MouseDown(press, MouseButton.Left);
        window.MouseMove(press + new Vector(0, 10), RawInputModifiers.LeftMouseButton);
        window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
        window.MouseUp(drop, MouseButton.Left);
        window.MouseMove(new Point(2, 2));
        Assert.That(effects.Children[2], Is.SameAs(draggedEffect), "The drag did not move the effect to the end.");
        Assert.That(
            await MovesFrom(window, Row(list, 0)),
            Is.False,
            "The rows slid into their new slots again after the drop."
        );
    }

    // Closing an expander with the list scrolled to its end clamps the offset. The list comes down as far as the rows
    // below the expander move up, instead of jumping down by the whole clamp, and then follows scrolling at once again.
    [AvaloniaTest]
    public async Task A_collapse_at_the_end_brings_the_list_down_instead_of_jumping()
    {
        var effects = new FilterEffectGroup { Children = { new Blur(), new DropShadow(), new InnerShadow() } };
        var element = new Element
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"clamp-motion-{Guid.NewGuid():N}.belm")),
            // The effects near the end of the list, in its last object.
            Objects =
            {
                new RectShape(),
                new RectShape { FilterEffect = { Value = effects } },
            },
        };
        using var tab = new Tab(element, height: 500);
        ElementPropertyTabView view = tab.View;
        var window = (Window)TopLevel.GetTopLevel(view)!;
        ScrollViewer scrollViewer = view.FindControl<ScrollViewer>("scrollViewer")!;
        ItemsControl groups = view.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "itemsControl");
        await UntilEveryRowMoves(view);
        var filters = (FilterEffectEditorViewModel)
            view.GetVisualDescendants().OfType<FilterEffectEditor>().Last().DataContext!;
        filters.IsExpanded.Value = true;
        await UntilEveryRowMoves(view);

        // At the end, with the list's move slowed so that the frame after the clamp shows where it is drawn.
        ImplicitMotion.SetDuration(scrollViewer, TimeSpan.FromSeconds(10));
        scrollViewer.Offset = new Vector(0, scrollViewer.Extent.Height);
        await Rendering(TimeSpan.FromMilliseconds(300));
        double end = scrollViewer.Offset.Y;
        Assert.That(end, Is.GreaterThan(0), "The list does not scroll.");
        (byte[] before, int rowBytes, _) = HeadlessTestHelpers.CaptureFramePixels(window);

        filters.IsExpanded.Value = false;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return scrollViewer.Offset.Y < end;
            },
            message: "Closing the expander did not clamp the offset."
        );
        (byte[] after, _, _) = HeadlessTestHelpers.CaptureFramePixels(window);
        int clamp = (int)Math.Round(end - scrollViewer.Offset.Y);
        Assert.That(clamp, Is.GreaterThanOrEqualTo(20), "The clamp is too small to tell a move from a jump.");
        int top = (int)scrollViewer.TranslatePoint(default, window)!.Value.Y;
        int shift = ShiftDown(before, after, rowBytes, top, (int)scrollViewer.Bounds.Width - 20, clamp);
        Assert.That(shift, Is.LessThan(clamp / 2), $"The list jumped down {shift} of the {clamp} px the offset lost.");

        // The move is a one-off: the list, which is the scroll viewer's content, loses the animation, and scrolling
        // moves it at once again.
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return !ImplicitMotion.IsActive(groups);
            },
            message: "The list kept animating its moves."
        );
    }

    // How far down the band at the top of the viewport is drawn in the second frame: the shift, up to most, at which
    // it best matches the first.
    private static int ShiftDown(byte[] before, byte[] after, int rowBytes, int top, int width, int most)
    {
        const int Band = 24;
        int y0 = top + 4;
        (int best, long bestDifference) = (0, long.MaxValue);
        for (int shift = 0; shift <= most; shift++)
        {
            long difference = 0;
            for (int row = 0; row < Band; row++)
            {
                int a = (y0 + row) * rowBytes;
                int b = (y0 + row + shift) * rowBytes;
                for (int x = 0; x < width * 4; x++)
                    difference += Math.Abs(before[a + x] - after[b + x]);
            }

            if (difference < bestDifference)
                (best, bestDifference) = (shift, difference);
        }

        return best;
    }

    // Long enough that the rows are still well on their way when MovesFrom first looks, even on a loaded machine.
    private static readonly TimeSpan s_slow = TimeSpan.FromSeconds(3);

    // Makes the rows of the list and the group below take s_slow to move.
    private static void SlowDown(ItemsControl list, Control groupBelow)
    {
        foreach (Control row in list.GetRealizedContainers())
            ImplicitMotion.SetDuration(row, s_slow);
        ImplicitMotion.SetDuration(groupBelow, s_slow);
    }

    // Whether what is drawn from the top of the visual down still changes after a change has been laid out, until
    // slowed rows would have arrived: whether something there was on its way rather than in place.
    private static async Task<bool> MovesFrom(Window window, Visual top)
    {
        // Past the frames that lay out an added row's content, the hover changes after a drop and the like, and well
        // before slowed rows arrive.
        await Rendering(TimeSpan.FromMilliseconds(300));
        byte[] now = PixelsFrom(window, top);
        await Rendering(s_slow);
        return !now.AsSpan().SequenceEqual(PixelsFrom(window, top));
    }

    // The window's pixels from the visual's layout top down, in a new frame.
    private static byte[] PixelsFrom(Window window, Visual top)
    {
        HeadlessTestHelpers.Render();
        (byte[] pixels, int rowBytes, PixelSize size) = HeadlessTestHelpers.CaptureFramePixels(window);
        int y = Math.Clamp((int)top.TranslatePoint(default, window)!.Value.Y, 0, size.Height);
        return pixels[(y * rowBytes)..];
    }

    private static async Task Rendering(TimeSpan duration)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < duration)
        {
            HeadlessTestHelpers.Render();
            await Task.Delay(20);
        }
    }

    private static ContentPresenter Row(ItemsControl list, int index) =>
        (ContentPresenter)list.ContainerFromIndex(index)!;

    // The element property tab showing the element, in a window.
    private sealed class Tab : IDisposable
    {
        private readonly HistoryManager _history = new(new OperationSequenceGenerator());
        private readonly ReactivePropertySlim<CoreObject?> _selected = new(null);
        private readonly ElementPropertyTabViewModel _model;
        private readonly Window _window;

        public Tab(Element element, double height = 1050)
        {
            var selection = new Mock<IEditorSelection>();
            selection.SetupGet(s => s.SelectedObject).Returns(_selected);
            selection.SetupGet(s => s.SelectedElements).Returns(new CoreList<Element>());
            var extensions = TestShell.Extensions;
            var factory = new PropertyEditorFactoryAdapter(extensions);
            var host = TestShell.CreateEditorContextMock();
            host.Setup(h => h.GetService(It.IsAny<Type>()))
                .Returns(
                    (Type type) =>
                        type == typeof(IEditorSelection) ? selection.Object
                        : type == typeof(IPropertyEditorFactory) ? factory
                        : type == typeof(ExtensionProvider) ? extensions
                        : type == typeof(HistoryManager) ? _history
                        : type == typeof(Beutl.Configuration.GlobalConfiguration) ? TestShell.Configuration
                        : type == typeof(Beutl.Media.FontManager) ? TestShell.FontManager
                        : type == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders
                        : type == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications
                        : null
                );
            _model = new ElementPropertyTabViewModel(host.Object) { ShowsAllProperties = { Value = true } };
            View = new ElementPropertyTabView { DataContext = _model };
            _window = new Window
            {
                Content = View,
                Width = 400,
                Height = height,
            };
            _model.Element.Value = element;
            _window.Show();
        }

        public ElementPropertyTabView View { get; }

        public void Dispose()
        {
            _window.Close();
            _model.Dispose();
            _selected.Dispose();
            _history.Dispose();
        }
    }

    // Every row of every plain list in the tab, the groups and the property rows in them alike.
    private static ContentPresenter[] Rows(ElementPropertyTabView view)
    {
        return view.GetVisualDescendants()
            .OfType<ItemsControl>()
            .Where(list => list.GetType() == typeof(ItemsControl))
            .SelectMany(list => Enumerable.Range(0, list.ItemCount).Select(list.ContainerFromIndex))
            .OfType<ContentPresenter>()
            .Where(row => row.IsEffectivelyVisible)
            .ToArray();
    }

    private static Task UntilEveryRowMoves(ElementPropertyTabView view)
    {
        return HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                ContentPresenter[] rows = Rows(view);
                return rows.Length > 1
                    && rows.All(row => ImplicitMotion.GetAnimatesOffset(row) && ImplicitMotion.IsActive(row));
            },
            message: "Not every row of the property tab moves with its layout."
        );
    }
}
