using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model;
using Dock.Model.Controls;
using Dock.Model.Core;
using static Beutl.HeadlessUITests.DockMotionScene;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class DockPaneMotionTests
{
    [AvaloniaTest]
    public void Panes_beside_one_that_closes_take_its_room_as_its_picture_goes_out()
    {
        using var scene = new DockMotionScene();
        scene.Factory.CloseDockable(scene.Right.ActiveDockable!);
        scene.Clock.Advance(Settled);
        var last = (ColoredTool)scene.Right.ActiveDockable!;
        Color color = last.Color;
        List<double> rights = [scene.PlaceOf(scene.Center).Right];

        scene.Factory.CloseDockable(last);
        bool sawPicture = false;
        EachFrame(scene, () =>
        {
            rights.Add(scene.PlaceOf(scene.Center).Right);
            if (scene.Closing is [{ Edges.Rect: { Width: > 40 } place }])
            {
                sawPicture = true;
                Assert.That(
                    scene.PixelAt(place.Center),
                    Is.EqualTo(((int)color.R, (int)color.G, (int)color.B)),
                    "The picture shows the tool."
                );
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(sawPicture, Is.True);
            Assert.That(rights, Is.Ordered.Ascending);
            Assert.That(rights.Distinct().Count(), Is.GreaterThan(8), string.Join(' ', rights));
            Assert.That(rights[^1], Is.EqualTo(1000));
            Assert.That(scene.Closing, Is.Empty);
        });
    }

    // Nothing has moved yet as a change is laid out, so a picture of what has gone looks like it did. Text that has subpixel
    // antialiasing, as on Linux, differs by as much as what is behind it is bright: very little in a dark window.
    [AvaloniaTest]
    public void What_has_gone_looks_as_it_did_when_it_sets_off([Values(1, 1.5, 2)] double scaling)
    {
        using var scene = new DockMotionScene(scaling: scaling);
        scene.Factory.CloseDockable(scene.Right.ActiveDockable!);
        scene.Clock.Advance(Settled);
        Rect pane = scene.PlaceOf(scene.Right);
        Rect content = pane.WithY(pane.Y + 40).WithHeight(pane.Height - 40);
        byte[] before = PixelsLaidOut(scene.Window, content);
        scene.Factory.CloseDockable(scene.Right.ActiveDockable!);
        Assert.That(Differ(before, PixelsLaidOut(scene.Window, content)), Is.LessThan(16), "a pane");
        scene.Clock.Advance(Settled);

        // One in the middle that is not selected, so the line stays where it is.
        scene.Open(scene.Center, index: 1);
        scene.Factory.SetActiveDockable(scene.Center.VisibleDockables![2]);
        scene.Clock.Advance(Settled);
        Rect tab = scene.PlaceOf(scene.TabOf(scene.Center.VisibleDockables[1])).Deflate(1);
        before = PixelsLaidOut(scene.Window, tab);
        scene.Factory.CloseDockable(scene.Center.VisibleDockables[1]);
        Assert.That(Differ(before, PixelsLaidOut(scene.Window, tab)), Is.LessThan(16), "a tab");
        scene.Clock.Advance(Settled);

        var hidden = (ColoredTool)scene.Left.VisibleDockables![1];
        scene.Factory.PinDockable(hidden);
        scene.Factory.PreviewPinnedDockable(hidden);
        scene.Clock.Advance(Settled);
        Rect tool = scene.PlaceOf(
            scene
                .Dock.GetVisualDescendants()
                .OfType<PinnedDockSlide>()
                .Single()
                .GetVisualDescendants()
                .OfType<ToolControl>()
                .Single()
        );
        content = tool.WithY(tool.Y + 40).WithHeight(tool.Height - 40);
        before = PixelsLaidOut(scene.Window, content);
        scene.Factory.HidePreviewingDockables(scene.Root);
        Assert.That(Differ(before, PixelsLaidOut(scene.Window, content)), Is.LessThan(16), "a hidden tool");
        scene.Clock.Advance(Settled);

        scene.Factory.PinDockable(scene.Left.VisibleDockables[0]);
        scene.Clock.Advance(Settled);
        foreach (string which in new[] { "a tool in the strip at an edge", "the last tool there" })
        {
            ToolPinItemControl item = scene.Dock.GetVisualDescendants().OfType<ToolPinItemControl>().First();
            Rect place = scene.PlaceOf(item);
            before = PixelsLaidOut(scene.Window, place);
            Assert.That(
                MemoryMarshal.Cast<byte, int>(before).ToArray().Distinct().Count(),
                Is.GreaterThan(4),
                "Its name is there."
            );
            scene.Factory.PinDockable((ColoredTool)item.DataContext!);
            Assert.That(Differ(before, PixelsLaidOut(scene.Window, place)), Is.LessThan(16), which);
            scene.Clock.Advance(Settled);
        }
    }

    [AvaloniaTest]
    public async Task What_has_gone_in_a_floating_window_stays_where_it_was()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-floating-picture");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        HostWindow? floating = null;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            BeutlDockFactory factory = editor.DockHost.Factory;
            IDockable kept = factory.GetAnchoredDock(DockAnchor.Left)!.VisibleDockables![^1];
            IDockable closed = factory.GetAnchoredDock(DockAnchor.Right)!.VisibleDockables![0];
            factory.FloatDockable(kept);
            HeadlessTestHelpers.Render(3);
            floating = factory.HostWindows.OfType<HostWindow>().Single();
            floating.RequestedThemeVariant = ThemeVariant.Dark;
            bool isSplit = new DockManager(new DockService()).ValidateTool(
                (ITool)closed,
                kept.Owner!,
                DragAction.Move,
                DockOperation.Right,
                bExecute: true
            );
            Assert.That(isSplit, Is.True);
            using var clock = new FrameClock(floating);
            clock.Advance(Settled);
            ToolControl tool = floating
                .GetVisualDescendants()
                .OfType<ToolControl>()
                .Single(tool => ReferenceEquals(tool.DataContext, closed.Owner));
            var place = new Rect(tool.TranslatePoint(default, floating)!.Value, tool.Bounds.Size);
            byte[] before = PixelsLaidOut(floating, place);

            factory.CloseDockable(closed);
            Assert.That(Differ(before, PixelsLaidOut(floating, place)), Is.LessThan(32));
        }
        finally
        {
            (floating as IHostWindow)?.Exit();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A timeline that grew from no height at all would make its clips on the way.
    [AvaloniaTest]
    public void A_pane_that_opens_is_laid_out_at_its_full_size_and_uncovered()
    {
        using var scene = new DockMotionScene();
        scene.CloseAll(scene.Bottom);
        scene.Clock.Advance(Settled);

        scene.Open(scene.Bottom);
        List<double> heights = [];
        List<Size> contents = [];
        EachFrame(scene, () =>
        {
            DockPane pane = scene.PaneOf(scene.Bottom);
            heights.Add(pane.Bounds.Height);
            contents.Add(((Control)pane.GetVisualChildren().Single()).Bounds.Size);
        });

        Assert.Multiple(() =>
        {
            Assert.That(heights[0], Is.LessThan(5));
            Assert.That(heights, Is.Ordered.Ascending);
            Assert.That(heights.Distinct().Count(), Is.GreaterThan(8));
            Assert.That(contents.Distinct(), Is.EqualTo(new[] { scene.PaneOf(scene.Bottom).Bounds.Size }));
        });
    }

    [AvaloniaTest]
    public void A_pane_opened_again_on_its_way_out_turns_back_from_where_it_is()
    {
        using var scene = new DockMotionScene();
        double full = scene.PlaceOf(scene.Right).Width;
        scene.CloseAll(scene.Right);
        scene.Clock.Advance(FrameClock.Frame * 4);
        double width = scene.Closing.Single().Edges.Rect.Width;
        Assert.That(width, Is.InRange(20, full - 20));

        scene.Open(scene.Right);
        EachFrame(scene, () =>
        {
            Assert.That(scene.PlaceOf(scene.Right).Width, Is.EqualTo(width).Within(60), "It jumped as it turned back.");
            width = scene.PlaceOf(scene.Right).Width;
        });

        Assert.That(width, Is.EqualTo(full).Within(1));
    }

    [AvaloniaTest]
    public void Panes_fill_the_dock_on_every_frame_of_any_change([Range(0, 5)] int seed)
    {
        var random = new Random(seed);
        using var scene = new DockMotionScene();
        for (int i = 0; i < 14; i++)
        {
            string change = scene.Change(random);
            EachFrame(scene, static () => { }, change);
            AssertSettled(scene, change);
        }
    }

    [AvaloniaTest]
    public void Changes_on_top_of_each_other_end_where_they_would_one_by_one([Range(0, 5)] int seed)
    {
        Dictionary<string, Rect> Run(bool reduceMotion)
        {
            var random = new Random(seed);
            var pauses = new Random(seed);
            using var scene = new DockMotionScene(reduceMotion);
            var changes = new List<string>();
            for (int i = 0; i < 14; i++)
            {
                changes.Add(scene.Change(random));
                scene.Clock.Advance(FrameClock.Frame * pauses.Next(1, 8));
            }

            scene.Clock.Advance(Settled);
            AssertSettled(scene, string.Join(", ", changes));
            return scene.Places();
        }

        Dictionary<string, Rect> moved = Run(reduceMotion: false);
        Dictionary<string, Rect> atOnce = Run(reduceMotion: true);
        Assert.That(moved.Keys, Is.EquivalentTo(atOnce.Keys));
        Assert.Multiple(() =>
        {
            foreach ((string pane, Rect place) in atOnce)
                Assert.That(IsNear(moved[pane], place), Is.True, $"{pane} is at {moved[pane]}, not at {place}.");
        });
    }

    // Dock turns a split when a pane is dropped beside the only one left in it. What closes in the split as it was before is
    // still there when it turns the next time.
    [AvaloniaTest]
    public void A_split_that_turns_again_and_again_ends_where_the_layout_has_it()
    {
        using var scene = new DockMotionScene();
        IDockable outermost = scene.Root.VisibleDockables!.Single();
        foreach (
            DockOperation side in new[]
            {
                DockOperation.Top,
                DockOperation.Right,
                DockOperation.Bottom,
                DockOperation.Left,
                DockOperation.Top,
            }
        )
        {
            ColoredTool tool = scene.Open(scene.Left);
            Assert.That(scene.Drop(tool, outermost, side), Is.True);
            outermost = scene.Root.VisibleDockables!.Single();
            scene.Clock.Advance(FrameClock.Frame * 3);
            Assert.That(scene.FindFault(), Is.Null, $"after a drop at the {side}");
            scene.Factory.CloseDockable(tool);
            scene.Clock.Advance(FrameClock.Frame * 2);
            Assert.That(scene.FindFault(), Is.Null, $"after the one at the {side} closed");
        }

        scene.Clock.Advance(Settled);
        AssertSettled(scene, "the last one closed");
        Assert.That(scene.Places().Keys, Is.EquivalentTo(new[] { "Left", "Center", "Bottom", "Right" }));
    }

    [AvaloniaTest]
    public void Where_motion_is_reduced_every_change_is_there_at_once()
    {
        var random = new Random(1);
        using var scene = new DockMotionScene(reduceMotion: true);
        for (int i = 0; i < 14; i++)
        {
            string change = scene.Change(random);
            scene.Clock.NextFrame();
            Assert.That(scene.FindFault(), Is.Null, change);
            AssertSettled(scene, change);
        }
    }

    [AvaloniaTest]
    public void Where_motion_is_reduced_a_pane_that_opens_fades_in_its_place()
    {
        using var scene = new DockMotionScene(reduceMotion: true);
        Assert.That(
            scene.Panes().Select(pane => pane.Opacity),
            Is.All.EqualTo(1),
            "What the dock starts with is there at once."
        );

        var tool = (ColoredTool)scene.Center.VisibleDockables![1];
        Assert.That(scene.Drop(tool, scene.Center, DockOperation.Right), Is.True);
        List<double> opacities = [];
        EachFrame(scene, () =>
        {
            DockPane opened = scene.Panes().Single(pane => ReferenceEquals(pane.Model, tool.Owner));
            Assert.That(scene.PlaceOf(opened), Is.EqualTo(new Rect(opened.Goal.Position, opened.Goal.Size)));
            Assert.That(scene.Panes().Where(pane => pane != opened).Select(pane => pane.Opacity), Is.All.EqualTo(1));
            opacities.Add(opened.Opacity);
        });

        Assert.Multiple(() =>
        {
            Assert.That(opacities[0], Is.LessThan(0.5));
            Assert.That(opacities, Is.Ordered.Ascending);
            Assert.That(opacities.Distinct().Count(), Is.GreaterThan(4));
            Assert.That(opacities[^1], Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void A_dragged_splitter_and_a_resized_window_take_the_panes_along_at_once()
    {
        using var scene = new DockMotionScene();
        double left = scene.PlaceOf(scene.Left).Width;
        DockPane splitter = scene.Panes().First(pane => pane.IsSplitter && pane.Bounds.Height > pane.Bounds.Width);
        Point at = HeadlessTestHelpers.Center(splitter, scene.Window);

        scene.Window.MouseMove(at);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseMove(at + new Vector(60, 0), RawInputModifiers.LeftMouseButton);
        scene.Clock.NextFrame();
        Assert.That(scene.PlaceOf(scene.Left).Width, Is.EqualTo(left + 60).Within(1));
        scene.Window.MouseUp(at + new Vector(60, 0), MouseButton.Left);

        scene.Window.Width = 900;
        scene.Clock.NextFrame();
        Assert.Multiple(() =>
        {
            Assert.That(scene.FindFault(), Is.Null);
            Assert.That(scene.PlaceOf(scene.Right).Right, Is.EqualTo(900).Within(1));
            Assert.That(scene.Panes().Any(pane => pane.IsMoving), Is.False);
        });
    }

    [AvaloniaTest]
    public void A_dock_that_comes_back_into_a_window_is_as_the_layout_has_it()
    {
        using var scene = new DockMotionScene();
        scene.CloseAll(scene.Right);
        scene.Clock.Advance(FrameClock.Frame * 3);
        Assert.That(scene.Closing, Is.Not.Empty);

        scene.Window.Content = null;
        scene.Clock.NextFrame();
        scene.CloseAll(scene.Left);
        scene.Window.Content = scene.Dock;
        scene.Clock.NextFrame();

        Assert.That(scene.Places().Keys, Is.EquivalentTo(new[] { "Center", "Bottom" }));
        Assert.That(scene.FindFault(), Is.Null);
        AssertSettled(scene, "coming back");
    }

    [AvaloniaTest]
    public async Task Another_layout_is_in_place_at_once_and_fades_in([Values] bool reduceMotion)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-layout-fade");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        bool reducedBefore = TestShell.Configuration.ViewConfig.ReduceMotion.Value;
        TestShell.Configuration.ViewConfig.ReduceMotion.Value = reduceMotion;
        ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            DockControl dock = window.GetVisualDescendants().OfType<DockControl>().Single();
            Assert.That(dock.Opacity, Is.EqualTo(1), "The first layout is there at once.");

            using var clock = new FrameClock(window);
            // One of the tools is hidden at an edge, which no other layout knows of.
            BeutlDockFactory factory = editor.DockHost.Factory;
            factory.PinDockable(factory.GetAnchoredDock(DockAnchor.Left)!.VisibleDockables![0]);
            clock.Advance(Settled);
            Assert.That(dock.GetVisualDescendants().OfType<ToolPinItemControl>().Count(), Is.EqualTo(1));

            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Portrait);
            clock.NextFrame();
            Rect[] places = Places();
            List<double> opacities = [dock.Opacity];
            for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
            {
                clock.NextFrame();
                opacities.Add(dock.Opacity);
                Assert.That(Places(), Is.EqualTo(places));
                Assert.That(
                    dock.GetVisualDescendants().OfType<DockPane>().Select(pane => pane.Opacity),
                    Is.All.EqualTo(1)
                );
            }

            Assert.Multiple(() =>
            {
                Assert.That(opacities[0], Is.LessThan(0.5));
                Assert.That(opacities, Is.Ordered.Ascending);
                Assert.That(opacities.Distinct().Count(), Is.GreaterThan(4));
                Assert.That(opacities[^1], Is.EqualTo(1));
            });

            Rect[] Places() =>
                [
                    .. dock.GetVisualDescendants()
                        .OfType<DockPane>()
                        .Where(pane => pane.TakesRoom)
                        .Select(pane => new Rect(pane.TranslatePoint(default, dock)!.Value, pane.Bounds.Size)),
                ];
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestShell.Configuration.ViewConfig.ReduceMotion.Value = reducedBefore;
        }
    }

    // By how much the pixels differ at most.
    private static int Differ(byte[] one, byte[] other) => one.Zip(other, (a, b) => Math.Abs(a - b)).Max();

    private static void EachFrame(DockMotionScene scene, Action check, string change = "the change")
    {
        for (TimeSpan at = TimeSpan.Zero; at < Settled; at += FrameClock.Frame)
        {
            scene.Clock.NextFrame();
            Assert.That(scene.FindFault(), Is.Null, $"{at.TotalMilliseconds:0} ms after {change}");
            check();
        }
    }

    // Nothing is on its way any more, and what the panes hold has their size.
    private static void AssertSettled(DockMotionScene scene, string after)
    {
        Assert.Multiple(() =>
        {
            Assert.That(scene.Splits().First().Motion!.Closing, Is.Empty, after);
            Assert.That(scene.FindUnsettledTab(), Is.Null, after);
            foreach (DockPane pane in scene.Panes().Where(pane => !pane.IsSplitter))
            {
                Assert.That(pane.IsMoving, Is.False, $"{pane.Model!.Id} moves after {after}");
                Assert.That(
                    ((Control)pane.GetVisualChildren().Single()).Bounds.Size,
                    Is.EqualTo(pane.Bounds.Size),
                    after
                );
            }
        });
    }

    private static bool IsNear(Rect one, Rect other) =>
        Math.Abs(one.X - other.X) <= 1
        && Math.Abs(one.Y - other.Y) <= 1
        && Math.Abs(one.Width - other.Width) <= 1
        && Math.Abs(one.Height - other.Height) <= 1;
}
