using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPixelSize = Beutl.Media.PixelSize;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
[TestFixture]
public sealed class PlayerViewFrameOnlyTests
{
    private const double ViewWidth = 800;
    private const double ViewHeight = 600;

    private static async Task<EditViewModel> OpenEditor()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("preview-frame-only")).Editor;
        editor.Scene.FrameSize.Value = new BtlPixelSize(1920, 1080);
        return editor;
    }

    // The window is wider than the view, so that the pointer can leave the view.
    private static (PlayerView View, Window Window) Show(EditViewModel editor, ThemeVariant? theme = null)
    {
        var view = new PlayerView
        {
            DataContext = editor.Player,
            Width = ViewWidth,
            Height = ViewHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var window = new Window
        {
            Content = view,
            Width = ViewWidth + 100,
            Height = ViewHeight,
            RequestedThemeVariant = theme ?? ThemeVariant.Default,
        };
        window.Show();
        HeadlessTestHelpers.Render(2);
        return (view, window);
    }

    private static T Part<T>(Player player, string name)
        where T : Control => player.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static AvaPoint FrameCenter(PlayerView view, Window window) =>
        HeadlessTestHelpers.Center(view.framePanel, window);

    private static Task Toggle(EditViewModel editor) =>
        SceneEditorExtension.Instance.RunAsync(
            editor,
            new ContextCommandExecution(SceneEditorExtension.TogglePreviewFrameOnlyCommandId)
        );

    [AvaloniaTest]
    public async Task The_frame_takes_the_whole_tab_and_the_editor_gets_its_zoom_back()
    {
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        try
        {
            Size before = view.framePanel.Bounds.Size;
            BtlMatrix zoomed = BtlMatrix.CreateScale(2, 2) * BtlMatrix.CreateTranslation(30, 20);
            editor.Player.FrameMatrix.Value = zoomed;

            await Toggle(editor);
            HeadlessTestHelpers.Render(2);
            Size inside = view.framePanel.Bounds.Size;
            Player player = view.Player;
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsFrameOnlyView.Value, Is.True);
                Assert.That(
                    before.Width,
                    Is.LessThan(ViewWidth),
                    "The rails' room comes out of the frame in the editor."
                );
                Assert.That(before.Height, Is.LessThan(ViewHeight - 40), "So do the seek bar and the footer.");
                Assert.That(inside.Width, Is.EqualTo(ViewWidth).Within(0.5));
                Assert.That(inside.Height, Is.EqualTo(ViewHeight).Within(0.5));
                Assert.That(editor.Player.FrameMatrix.Value, Is.EqualTo(BtlMatrix.Identity), "The view starts at fit.");
                Assert.That(Part<ContentPresenter>(player, "InnerLeftPresenter").IsVisible, Is.False);
                Assert.That(Part<ContentPresenter>(player, "InnerRightPresenter").IsVisible, Is.False);
                Assert.That(view.editingOverlays.IsVisible, Is.False);
                Assert.That(view.frameOnlyButton.IsEffectivelyVisible, Is.True, "The bar's button leaves the view.");
                Assert.That(
                    AutomationProperties.GetName(view.frameOnlyButton),
                    Is.EqualTo(Strings.ExitPreviewFrameOnly)
                );
                Assert.That(
                    view.CanUsePreviewToolShortcut(view.framePanel),
                    Is.False,
                    "The view has no tools to choose."
                );
            });

            await Toggle(editor);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsFrameOnlyView.Value, Is.False);
                Assert.That(editor.Player.FrameMatrix.Value, Is.EqualTo(zoomed));
                Assert.That(view.framePanel.Bounds.Size, Is.EqualTo(before));
                Assert.That(Part<ContentPresenter>(player, "InnerLeftPresenter").IsVisible, Is.True);
                Assert.That(view.editingOverlays.IsVisible, Is.True);
                Assert.That(AutomationProperties.GetName(view.frameOnlyButton), Is.EqualTo(Strings.PreviewFrameOnly));
            });
        }
        finally
        {
            editor.Player.SetFrameOnlyView(false);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_bar_shows_while_the_pointer_moves_and_stays_while_it_is_over_the_bar()
    {
        TimeSpan saved = Player.FooterRevealDuration;
        Player.FooterRevealDuration = TimeSpan.FromMilliseconds(300);
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        Player player = view.Player;
        // The bar hides on a real-time timer, which a loaded runner can reach before a check reads it, so the reveals are
        // recorded as they happen.
        bool shown = false;
        player.PropertyChanged += (_, e) =>
            shown |= e.Property == Player.IsFooterRevealedProperty && e.NewValue is true;
        try
        {
            editor.Player.SetFrameOnlyView(true);
            HeadlessTestHelpers.Render(2);
            Panel bar = Part<Panel>(player, "PART_FooterHost");
            Assert.That(shown, Is.True, "Entering shows the bar a moment, to say where it went.");

            await HeadlessTestHelpers.WaitUntilAsync(
                () => !player.IsFooterRevealed,
                TimeSpan.FromSeconds(5),
                "The bar should hide once the pointer is still."
            );
            Assert.That(bar.IsHitTestVisible, Is.False, "A hidden bar takes no clicks.");

            AvaPoint center = FrameCenter(view, window);
            shown = false;
            window.MouseMove(center);
            HeadlessTestHelpers.Settle();
            Assert.That(shown, Is.True, "A move shows the bar.");

            // Over the bar it stays, past the time it would hide in. The bar can hide before the pointer gets over it, and the
            // next move shows it again.
            var play = Part<ToggleButton>(player, "PART_PlayButton");
            AvaPoint onPlay = HeadlessTestHelpers.Center(play, window);
            int moves = 0;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    window.MouseMove(onPlay + new AvaPoint(moves++ % 2, 0));
                    return bar.IsPointerOver;
                },
                message: "The pointer never got over the bar."
            );
            await Task.Delay(800);
            HeadlessTestHelpers.Settle();
            Assert.That(player.IsFooterRevealed, Is.True, "The bar should stay while the pointer is over it.");

            // Leaving the view hides it at once.
            window.MouseMove(center);
            HeadlessTestHelpers.Settle();
            window.MouseMove(new AvaPoint(ViewWidth + 50, ViewHeight / 2));
            HeadlessTestHelpers.Settle();
            Assert.That(player.IsFooterRevealed, Is.False, "The bar should hide when the pointer leaves the view.");

            // A key shows it, so that the time a step reached can be read.
            view.framePanel.Focus();
            shown = false;
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            HeadlessTestHelpers.Settle();
            Assert.That(shown, Is.True, "A key shows the bar.");
        }
        finally
        {
            Player.FooterRevealDuration = saved;
            editor.Player.SetFrameOnlyView(false);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_bar_stays_while_the_keyboard_is_in_it_but_not_after_a_click_focused_it()
    {
        TimeSpan saved = Player.FooterRevealDuration;
        Player.FooterRevealDuration = TimeSpan.FromMilliseconds(300);
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        try
        {
            editor.Player.SetFrameOnlyView(true);
            HeadlessTestHelpers.Render(2);
            Player player = view.Player;
            var loop = Part<ToggleButton>(player, "PART_LoopButton");
            await HeadlessTestHelpers.WaitUntilAsync(() => !player.IsFooterRevealed, TimeSpan.FromSeconds(5));

            // Tab from outside the view reaches the hidden bar without a key passing through the view.
            loop.Focus(NavigationMethod.Tab);
            HeadlessTestHelpers.Settle();
            Assert.That(player.IsFooterRevealed, Is.True, "Focus entering the hidden bar should show it.");
            await Task.Delay(800);
            HeadlessTestHelpers.Settle();
            Assert.That(player.IsFooterRevealed, Is.True, "A control tabbed to should keep the bar in sight.");

            // Focus from a click holds nothing, or the bar would stay after every click on it. A control focused already
            // keeps how it got the focus, so the focus leaves first.
            view.framePanel.Focus();
            loop.Focus(NavigationMethod.Pointer);
            Assert.That(loop.IsFocused, Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !player.IsFooterRevealed,
                TimeSpan.FromSeconds(5),
                "The bar should hide when a click gave the focus."
            );
        }
        finally
        {
            Player.FooterRevealDuration = saved;
            editor.Player.SetFrameOnlyView(false);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_click_plays_and_the_wheel_and_the_middle_button_only_look()
    {
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        PlayerViewModel player = editor.Player;
        int plays = 0;
        using IDisposable counter = player.PlayPause.Subscribe(() =>
        {
            plays++;
            return Task.CompletedTask;
        });
        try
        {
            player.SetFrameOnlyView(true);
            HeadlessTestHelpers.Render(2);
            AvaPoint center = FrameCenter(view, window);
            TimelineTestHost.WaitForHitTest(window, view.framePanel, center);

            // A left drag is no click, and neither moves nor pans anything.
            window.MouseDown(center, MouseButton.Left);
            window.MouseMove(center + new AvaPoint(40, 30), RawInputModifiers.LeftMouseButton);
            window.MouseUp(center + new AvaPoint(40, 30), MouseButton.Left);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(plays, Is.Zero, "A drag should not play.");
                Assert.That(player.FrameMatrix.Value, Is.EqualTo(BtlMatrix.Identity), "A left drag should not pan.");
            });

            window.MouseWheel(center, new Vector(0, 1), RawInputModifiers.Control);
            HeadlessTestHelpers.Settle();
            BtlMatrix zoomed = player.FrameMatrix.Value;

            // A step away from the drag's press, so that the next press is not taken for a double click.
            AvaPoint panStart = center + new AvaPoint(6, 6);
            window.MouseDown(panStart, MouseButton.Middle);
            window.MouseMove(panStart + new AvaPoint(50, 0), RawInputModifiers.MiddleMouseButton);
            window.MouseUp(panStart + new AvaPoint(50, 0), MouseButton.Middle);
            HeadlessTestHelpers.Settle();
            BtlMatrix panned = player.FrameMatrix.Value;

            Size frame = view.framePanel.Bounds.Size;
            HeadlessTestHelpers.Click(
                view.framePanel,
                new AvaPoint(frame.Width / 2 - 60, frame.Height / 2 + 40),
                ticks: 0
            );

            Assert.Multiple(() =>
            {
                Assert.That(zoomed.M11, Is.GreaterThan(1), "Ctrl and the wheel should zoom.");
                Assert.That(panned.M31 - zoomed.M31, Is.EqualTo(50).Within(0.5), "The middle button should pan.");
                Assert.That(panned.M11, Is.EqualTo(zoomed.M11), "The middle button should pan, not zoom.");
                Assert.That(player.FrameMatrix.Value, Is.EqualTo(panned), "A click should not pan.");
                Assert.That(plays, Is.EqualTo(1), "A click should play or pause.");
                Assert.That(player.IsMoveMode.Value, Is.True, "The pan's hand should give the tool back.");
            });
        }
        finally
        {
            await player.Pause();
            player.SetFrameOnlyView(false);
            window.Close();
        }
    }

    // With the hand tool chosen, the pan gives back the tool it took, and no tool change resets the pointer.
    [AvaloniaTest]
    public async Task A_pan_with_the_hand_tool_chosen_leaves_the_plain_pointer()
    {
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        PlayerViewModel player = editor.Player;
        try
        {
            player.SelectPreviewTool(PreviewTool.Hand);
            player.SetFrameOnlyView(true);
            HeadlessTestHelpers.Render(2);
            AvaPoint center = FrameCenter(view, window);
            TimelineTestHost.WaitForHitTest(window, view.framePanel, center);

            window.MouseDown(center, MouseButton.Middle);
            window.MouseMove(center + new AvaPoint(30, 0), RawInputModifiers.MiddleMouseButton);
            window.MouseUp(center + new AvaPoint(30, 0), MouseButton.Middle);
            HeadlessTestHelpers.Settle();

            Assert.That(view.framePanel.Cursor, Is.Null);
        }
        finally
        {
            player.SetFrameOnlyView(false);
            player.SelectPreviewTool(PreviewTool.Move);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_bar_button_gives_the_frame_the_focus_and_Esc_leaves()
    {
        EditViewModel editor = await OpenEditor();
        (PlayerView view, Window window) = Show(editor);
        try
        {
            AvaPoint onButton = HeadlessTestHelpers.Center(view.frameOnlyButton, window);
            TimelineTestHost.WaitForHitTest(window, view.frameOnlyButton, onButton);
            HeadlessTestHelpers.Click(view.frameOnlyButton, move: true);
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsFrameOnlyView.Value, Is.True);
                Assert.That(view.Player.IsFooterRevealed, Is.True, "The pointer is over the bar.");
                Assert.That(
                    view.framePanel.IsFocused,
                    Is.True,
                    "The button's focus should go to the frame, or Space would press the button again."
                );
            });

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsFrameOnlyView.Value, Is.False);
                Assert.That(view.IsKeyboardFocusWithin, Is.True);
            });
        }
        finally
        {
            editor.Player.SetFrameOnlyView(false);
            window.Close();
        }
    }

    // The view shows the clean frame, as the presentation window does, and the editor's again after it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_view_shows_the_clean_frame_without_the_editing_overlays(bool dark)
    {
        TestGpu.RequireAnyDevice();
        EditorConfig config = TestShell.Configuration.EditorConfig;
        bool guides = config.IsPreviewGuideEnabled.Value;
        config.IsPreviewGuideEnabled.Value = true;
        EditViewModel editor = await OpenEditor();
        PlayerViewModel player = editor.Player;
        var shape = new RectShape
        {
            Width = { Value = 640 },
            Height = { Value = 360 },
            Fill = { Value = new SolidColorBrush(Colors.CornflowerBlue) },
        };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));
        editor.GetRequiredService<IEditorSelection>().Select(shape);
        (PlayerView view, Window window) = Show(editor, dark ? ThemeVariant.Dark : ThemeVariant.Light);
        string theme = dark ? "dark" : "light";
        var image = (BitmapView)view.image;
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return image.Source is not null && ReferenceEquals(image.Source, player.EditorPreviewImage.Value);
                },
                message: "The editor's frame never came."
            );
            HeadlessCapture.SaveIfRequested(view, nameof(PlayerViewFrameOnlyTests), $"editor-{theme}");

            player.SetFrameOnlyView(true);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return player.CleanPreviewImage.Value is { } clean && ReferenceEquals(image.Source, clean);
                },
                message: "The clean frame never came."
            );
            // The bar fades in real time.
            Panel bar = Part<Panel>(view.Player, "PART_FooterHost");
            window.MouseMove(FrameCenter(view, window));
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return bar.Opacity == 1;
                },
                message: "The bar never showed."
            );
            HeadlessCapture.SaveIfRequested(view, nameof(PlayerViewFrameOnlyTests), $"frame-only-revealed-{theme}");

            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !view.Player.IsFooterRevealed && bar.Opacity == 0;
                },
                TimeSpan.FromSeconds(5),
                "The bar never hid."
            );
            HeadlessCapture.SaveIfRequested(view, nameof(PlayerViewFrameOnlyTests), $"frame-only-{theme}");
            Assert.That(view.editingOverlays.IsEffectivelyVisible, Is.False);

            player.SetFrameOnlyView(false);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ReferenceEquals(image.Source, player.EditorPreviewImage.Value);
                },
                message: "The editor's frame never came back."
            );
            Assert.That(player.CleanPreviewConsumerCount, Is.Zero, "Leaving should stop the clean frame's copies.");
        }
        finally
        {
            player.SetFrameOnlyView(false);
            config.IsPreviewGuideEnabled.Value = guides;
            HeadlessTestHelpers.Settle();
            window.Close();
        }
    }
}
