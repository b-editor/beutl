using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Testing.Headless;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Inpc;
using Dock.Model.Inpc.Controls;
using Orientation = Dock.Model.Core.Orientation;

namespace Beutl.HeadlessUITests;

// A dock of plain colored tools, two in each pane, on a clock that stands still between frames:
//
//   Left | Center | Right
//        | Bottom |
internal sealed class DockMotionScene : IDisposable
{
    public static readonly TimeSpan Settled = TimeSpan.FromMilliseconds(500);

    // How much of its way something has gone in the first frame that it moves in.
    public const double FirstStep = 0.18;

    // Splitters come and go without a picture, and Dock lays out one too many beside an empty pane.
    private const double Splitter = 5.5;

    private static readonly Color[] s_colors =
    [
        Colors.Firebrick,
        Colors.SeaGreen,
        Colors.RoyalBlue,
        Colors.Goldenrod,
        Colors.MediumOrchid,
        Colors.DarkCyan,
        Colors.Coral,
        Colors.OliveDrab,
    ];

    private static readonly DockOperation[] s_sides =
    [
        DockOperation.Left,
        DockOperation.Right,
        DockOperation.Top,
        DockOperation.Bottom,
    ];

    private readonly bool _reducedBefore = TestShell.Configuration.ViewConfig.ReduceMotion.Value;
    private readonly DockManager _manager = new(new DockService());
    private int _tools;

    public DockMotionScene(bool reduceMotion = false, double scaling = 1)
    {
        Left = NewPane("Left", Alignment.Left, 0.25);
        Center = NewPane("Center", Alignment.Unset, 0.6);
        Bottom = NewPane("Bottom", Alignment.Bottom, 0.4);
        Right = NewPane("Right", Alignment.Right, 0.25);
        IProportionalDock outermost = NewSplit(
            Orientation.Horizontal,
            double.NaN,
            Left,
            NewSplit(Orientation.Vertical, 0.5, Center, Bottom),
            Right
        );
        Root = Factory.CreateRootDock();
        Root.VisibleDockables = Factory.CreateList<IDockable>(outermost);
        Root.DefaultDockable = Root.ActiveDockable = outermost;
        Factory.InitLayout(Root);

        Dock = new DockControl { Factory = Factory, Layout = Root };
        Window = new Window
        {
            Width = 1000,
            Height = 600,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = Dock,
        };
        // The mark shows whether a picture of the tool has its size and its place.
        Window.DataTemplates.Add(
            new FuncDataTemplate<ColoredTool>(
                (tool, _) =>
                    new Border
                    {
                        Background = new SolidColorBrush(tool?.Color ?? default),
                        Child = new Border
                        {
                            Width = 40,
                            Height = 20,
                            Margin = new Thickness(20),
                            Background = Brushes.White,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            VerticalAlignment = VerticalAlignment.Top,
                        },
                    }
            )
        );
        TestShell.Configuration.ViewConfig.ReduceMotion.Value = reduceMotion;
        ControlConfiguration.SetConfiguration(Window, TestShell.Configuration);
        Window.Show();
        Window.SetRenderScaling(scaling);
        HeadlessTestHelpers.Render(3);
        Clock = new FrameClock(Window);
        Clock.Advance(Settled);
    }

    public PlainFactory Factory { get; } = new();

    public IRootDock Root { get; }

    public IToolDock Left { get; }

    public IToolDock Center { get; }

    public IToolDock Bottom { get; }

    public IToolDock Right { get; }

    public DockControl Dock { get; }

    public Window Window { get; }

    public FrameClock Clock { get; }

    public IToolDock[] Docks => [.. Traverse(Root).OfType<IToolDock>()];

    public ColoredTool[] Tools => [.. Docks.SelectMany(dock => dock.VisibleDockables!).OfType<ColoredTool>()];

    public ColoredTool[] HiddenTools =>
        [
            .. new[]
            {
                Root.LeftPinnedDockables,
                Root.RightPinnedDockables,
                Root.TopPinnedDockables,
                Root.BottomPinnedDockables,
            }
                .SelectMany(tools => tools ?? [])
                .OfType<ColoredTool>(),
        ];

    // The pictures of panes that have gone, in the coordinates of the dock.
    public PanePlace[] Closing => [.. Splits().First().Motion!.Closing.Where(place => place.Picture is not null)];

    public ColoredTool Open(IToolDock dock, int? index = null)
    {
        ColoredTool tool = NewTool();
        Factory.InsertDockable(dock, tool, index ?? dock.VisibleDockables!.Count);
        Factory.SetActiveDockable(tool);
        return tool;
    }

    public void CloseAll(IToolDock dock)
    {
        foreach (IDockable tool in dock.VisibleDockables!.ToArray())
            Factory.CloseDockable(tool);
    }

    // As a drop on one of the target's zones does.
    public bool Drop(ColoredTool tool, IDockable target, DockOperation operation) =>
        _manager.ValidateTool(tool, target, DragAction.Move, operation, bExecute: true);

    // Does one thing to the layout that a user can do, and says what.
    public string Change(Random random)
    {
        ColoredTool[] tools = Tools;
        ColoredTool[] hidden = HiddenTools;
        IToolDock[] shown = [.. Docks.Where(dock => dock.VisibleDockables!.Count > 0)];
        ColoredTool? tool = tools.Length > 1 ? Pick(tools) : null;
        string from = tool?.Owner?.Id ?? "";
        switch (random.Next(12))
        {
            case 0:
                IToolDock dock = Pick(Docks);
                return $"opened {Open(dock).Id} in {dock.Id}";
            case 1 or 2 when tool is not null:
                Factory.CloseDockable(tool);
                return $"closed {tool.Id} of {from}";
            case 3 when shown.Length > 1:
                IToolDock emptied = Pick(shown);
                CloseAll(emptied);
                return $"closed all of {emptied.Id}";
            case 4 or 5 or 6 when tool is not null:
                return Move(tool, Pick(shown), Pick([.. s_sides, DockOperation.Fill]));
            case 7 when tool is not null:
                return Move(tool, Root.VisibleDockables!.OfType<IProportionalDock>().First(), Pick(s_sides));
            case 8 when tool is not null:
                Factory.PinDockable(tool);
                return $"hid {tool.Id} of {from}";
            case 9 when hidden.Length > 0:
                ColoredTool back = Pick(hidden);
                Factory.PinDockable(back);
                return $"brought back {back.Id}";
            case 10 when hidden.Length > 0:
                ColoredTool slid = Pick(hidden);
                Factory.TogglePreviewPinnedDockable(slid);
                return $"slid {slid.Id} out or back";
            default:
                Window.Width = 800 + (random.Next(5) * 60);
                return $"resized to {Window.Width}";
        }

        T Pick<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];

        string Move(ColoredTool moved, IDockable target, DockOperation operation)
        {
            bool done = Drop(moved, target, operation);
            if (moved.Owner is { Id: null or "" } added)
                added.Id = $"With{moved.Id}";
            return $"dropped {moved.Id} of {from} on {target.Id} {operation} {done}";
        }
    }

    public IEnumerable<DockPanesControl> Splits() => Dock.GetVisualDescendants().OfType<DockPanesControl>();

    // The panes in sight and the splitters between them.
    public DockPane[] Panes() =>
        [
            .. Splits()
                .Where(split => split.IsEffectivelyVisible)
                .SelectMany(split => split.Panes)
                .Where(pane =>
                    pane.IsSplitter
                        ? pane.Bounds is { Width: > 0, Height: > 0 }
                        : pane is { TakesRoom: true, Model: IToolDock }
                ),
        ];

    public DockPane PaneOf(IDockable dock) =>
        Splits().SelectMany(split => split.Panes).Single(pane => ReferenceEquals(pane.Model, dock));

    public Rect PlaceOf(Visual visual) => new(visual.TranslatePoint(default, Dock)!.Value, visual.Bounds.Size);

    public Rect PlaceOf(IDockable dock) => PlaceOf(PaneOf(dock));

    // Where the panes are, by the names of their docks.
    public Dictionary<string, Rect> Places() =>
        Panes().Where(pane => !pane.IsSplitter).ToDictionary(pane => pane.Model!.Id, pane => PlaceOf(pane));

    public ToolTabStripItem TabOf(IDockable tool) =>
        Dock.GetVisualDescendants().OfType<ToolTabStripItem>().Single(tab => ReferenceEquals(tab.DataContext, tool));

    // Where the compositor draws a visual that it moves.
    public double DrawnX(Visual visual) =>
        visual.TranslatePoint(default, Dock)!.Value.X + ElementComposition.GetElementVisual(visual)!.Translation.X;

    public (int R, int G, int B) PixelAt(Point point)
    {
        using var frame = Window.CaptureRenderedFrame()!;
        return HeadlessTestHelpers.ReadPixel(frame, PixelPoint.FromPoint(point, Window.RenderScaling));
    }

    public byte[] PixelsIn(Rect area) => PixelsIn(Window, area);

    // Lays out what has changed, as the frame does that shows the change first. Nothing has moved in that one yet, and it is
    // over by the end of the clock's next frame.
    public static void LayOut(Window window)
    {
        // What the end of a layout pass changes is laid out in another one.
        for (int i = 0; i < 3; i++)
            window.UpdateLayout();
    }

    // What the window shows in the area in that frame, one row of pixels after another.
    public static byte[] PixelsLaidOut(Window window, Rect area)
    {
        LayOut(window);
        double scaling = window.RenderScaling;
        PixelRect rect = PixelRect.FromRect(area, scaling);
        using var picture = new RenderTargetBitmap(
            PixelSize.FromSize(window.ClientSize, scaling),
            new Vector(96 * scaling, 96 * scaling)
        );
        picture.Render(window);
        byte[] pixels = new byte[rect.Width * rect.Height * 4];
        GCHandle handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            picture.CopyPixels(rect, handle.AddrOfPinnedObject(), pixels.Length, rect.Width * 4);
        }
        finally
        {
            handle.Free();
        }

        return pixels;
    }

    // What the window shows in the area, one row of pixels after another.
    public static byte[] PixelsIn(Window window, Rect area)
    {
        (byte[] pixels, int rowBytes, _) = HeadlessTestHelpers.CaptureFramePixels(window);
        PixelRect rect = PixelRect.FromRect(area, window.RenderScaling);
        return
        [
            .. Enumerable
                .Range(rect.Y, rect.Height)
                .SelectMany(y => pixels.AsSpan((y * rowBytes) + (rect.X * 4), rect.Width * 4).ToArray()),
        ];
    }

    // What is wrong with how the panes fill the dock, if anything is: two lie on each other, or there is a gap between them
    // that no picture of a closing one covers.
    public string? FindFault()
    {
        DockPane[] panes = Panes();
        if (panes.All(pane => pane.IsSplitter))
            return null;

        Rect dock = PlaceOf(Splits().Single(split => split.Pane is null));
        Rect[] places = [.. panes.Select(pane => PlaceOf(pane))];
        for (int i = 0; i < places.Length; i++)
        {
            for (int j = i + 1; j < places.Length; j++)
            {
                if (places[i].Intersect(places[j]) is { Width: > Splitter, Height: > Splitter })
                    return $"{panes[i].Model!.Id} at {places[i]} lies on {panes[j].Model!.Id} at {places[j]}";
            }
        }

        Rect gap = FindGap(
            dock,
            [.. places, .. Closing.Select(place => place.Edges.Rect.Translate((Vector)dock.Position))]
        );
        return gap is { Width: > Splitter, Height: > Splitter } ? $"there is a gap at {gap}" : null;
    }

    // What is still on its way among the tabs, in the panes and at the edges, or is not beside the one before it.
    public string? FindUnsettledTab()
    {
        foreach (
            ToolTabsPanel panel in Dock.GetVisualDescendants()
                .OfType<ToolTabsPanel>()
                .Where(panel => panel.IsEffectivelyVisible)
        )
        {
            bool isUpright = panel.Orientation == Avalonia.Layout.Orientation.Vertical;
            double at = 0;
            foreach (Control tab in panel.Children.Where(tab => tab.IsVisible))
            {
                Rect place = tab.Bounds;
                if (
                    Math.Abs((isUpright ? place.Top : place.Left) - at) > 0.01
                    || tab.Clip is not null
                    || ElementComposition.GetElementVisual(tab)!.Translation != default
                )
                {
                    return $"{((IDockable)tab.DataContext!).Id} at {place}";
                }

                at = isUpright ? place.Bottom : place.Right;
            }

            if (Math.Abs((isUpright ? panel.DesiredSize.Height : panel.DesiredSize.Width) - at) > 0.01)
                return $"{panel.Children.Count} tabs in {panel.DesiredSize}, not {at}";
        }

        return null;
    }

    public void Dispose()
    {
        Clock.Dispose();
        Window.Close();
        HeadlessTestHelpers.Settle();
        TestShell.Configuration.ViewConfig.ReduceMotion.Value = _reducedBefore;
    }

    // The widest rectangle of the area that nothing covers.
    private static Rect FindGap(Rect area, Rect[] covered)
    {
        double[] xs = Edges(rect => rect.Left, rect => rect.Right);
        double[] ys = Edges(rect => rect.Top, rect => rect.Bottom);
        Rect widest = default;
        for (int left = 0; left < xs.Length; left++)
        {
            for (int right = left + 1; right < xs.Length; right++)
            {
                for (int top = 0; top < ys.Length; top++)
                {
                    for (int bottom = top + 1; bottom < ys.Length; bottom++)
                    {
                        var rect = new Rect(new Point(xs[left], ys[top]), new Point(xs[right], ys[bottom]));
                        if (
                            Math.Min(rect.Width, rect.Height) > Math.Min(widest.Width, widest.Height)
                            && !covered.Any(other => other.Intersect(rect) is { Width: > 0.01, Height: > 0.01 })
                        )
                        {
                            widest = rect;
                        }
                    }
                }
            }
        }

        return widest;

        double[] Edges(Func<Rect, double> start, Func<Rect, double> end) =>
            [
                .. covered
                    .SelectMany(rect => new[] { start(rect), end(rect) })
                    .Append(start(area))
                    .Append(end(area))
                    .Where(at => at >= start(area) && at <= end(area))
                    .Distinct()
                    .Order(),
            ];
    }

    private static IEnumerable<IDockable> Traverse(IDockable node) =>
        node is IDock { VisibleDockables: { } children } ? children.SelectMany(Traverse).Prepend(node) : [node];

    private ColoredTool NewTool() =>
        new()
        {
            Id = $"Tool{_tools}",
            Title = $"Tool {_tools}",
            Color = s_colors[_tools++ % s_colors.Length],
        };

    private IToolDock NewPane(string id, Alignment alignment, double proportion)
    {
        IToolDock pane = Factory.CreateToolDock();
        pane.Id = id;
        pane.Alignment = alignment;
        pane.Proportion = proportion;
        pane.GripMode = GripMode.Hidden;
        pane.VisibleDockables = Factory.CreateList<IDockable>(NewTool(), NewTool());
        pane.ActiveDockable = pane.VisibleDockables[0];
        return pane;
    }

    private IProportionalDock NewSplit(Orientation orientation, double proportion, params IDockable[] panes)
    {
        IProportionalDock split = Factory.CreateProportionalDock();
        split.Orientation = orientation;
        split.Proportion = proportion;
        split.VisibleDockables = Factory.CreateList<IDockable>();
        foreach (IDockable pane in panes)
        {
            if (split.VisibleDockables.Count > 0)
                split.VisibleDockables.Add(Factory.CreateProportionalDockSplitter());
            split.VisibleDockables.Add(pane);
        }

        return split;
    }

    // The panes that the scene starts with stay when they empty, as those of Beutl's own layouts do (see BeutlDockFactory).
    public sealed class PlainFactory : Factory
    {
        public override void CollapseDock(IDock dock)
        {
            if (dock.Id is not ("Left" or "Center" or "Bottom" or "Right"))
                base.CollapseDock(dock);
        }
    }

    public sealed class ColoredTool : Tool
    {
        public Color Color { get; init; }
    }
}
