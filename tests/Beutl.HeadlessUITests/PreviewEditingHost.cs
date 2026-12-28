using System.Reactive.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Point = Avalonia.Point;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The editor with objects in the preview, which a test presses and drags as a user does. Points are those of the frame, in its pixels.
internal sealed class PreviewEditingHost : IDisposable
{
    public const int FrameWidth = 1280;
    public const int FrameHeight = 720;
    public const string BoxFont = "Beutl Test Axes";

    // The middle of the frame.
    public static readonly Point Middle = new(FrameWidth / 2.0, FrameHeight / 2.0);

    private PreviewEditingHost(EditViewModel editor, Window window, IReadOnlyList<Element> elements)
    {
        Editor = editor;
        Window = window;
        Elements = elements;
        View = window.GetVisualDescendants().OfType<PlayerView>().Single();
    }

    public EditViewModel Editor { get; }

    public Window Window { get; }

    public PlayerView View { get; }

    // In the order of the objects that it was opened with, from the lowest layer up.
    public IReadOnlyList<Element> Elements { get; }

    public PlayerViewModel Player => Editor.Player;

    public HistoryManager History => Editor.HistoryManager;

    public IEditorSelection Selection => Editor.GetRequiredService<IEditorSelection>();

    public PreviewSelectionBar Bar => View.selectionBar;

    public bool ShowsBar => RevealMotion.GetIsShown(Bar) && Bar.IsEffectivelyVisible;

    public IEnumerable<PreviewAction> BarActions
        => Bar.GetLogicalDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).Select(button => (PreviewAction)button.Tag!);

    public FAMenuFlyout Menu => (FAMenuFlyout)View.framePanel.ContextFlyout!;

    public IEnumerable<PreviewAction> MenuActions
        => Menu.Items.OfType<Control>().Where(item => item is { IsVisible: true, Tag: PreviewAction }).Select(item => (PreviewAction)item.Tag!);

    public static async Task<PreviewEditingHost> OpenAsync(params Func<EngineObject>[] objects)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-editing", FrameWidth, FrameHeight);
        var elements = new List<Element>();
        for (int i = 0; i < objects.Length; i++)
        {
            elements.AddRange(
                (await TestShell.AddElementAsync(editor, objects[i], MediaTime.Zero, MediaTime.FromSeconds(4), i)).Elements);
        }

        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1512,
            Height = 945,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        window.Show();
        HeadlessTestHelpers.Render(3);
        editor.Player.IsMoveMode.Value = true;
        var host = new PreviewEditingHost(editor, window, elements);
        await host.RenderAsync();
        return host;
    }

    // Gives the project the font of the tests in which "0" is a full box.
    public async Task AddBoxFontAsync()
    {
        using Stream stream = typeof(PreviewEditingHost).Assembly.GetManifestResourceStream("FontWithAxes.ttf")!;
        Editor.GetRequiredService<FontManager>().AddFont(stream);
        await RenderAsync();
    }

    // Waits for a new frame, and for what the frame changes on the UI thread.
    public async Task RenderAsync()
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
        {
            Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TestLimits.Hang);
        }

        // The handles ask the render thread where the object is, and then a gradient or a caret does.
        for (int i = 0; i < 3; i++) RenderThreadDrain.Drain(TestLimits.Hang);
        HeadlessTestHelpers.Render(3);
    }

    // Until what fades has arrived.
    public async Task CaptureAsync(string name)
    {
        if (!HeadlessCapture.IsRequested) return;

        await Task.Delay(300);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(Window, "PreviewEditing", name);
    }

    public Point ToWindow(Point framePoint)
    {
        double scale = View.image.Bounds.Width / FrameWidth;
        return View.image.TranslatePoint(new Point(framePoint.X * scale, framePoint.Y * scale), Window)!.Value;
    }

    // The next press is the first click of its own, even at the same place and right after this one. Two clicks are a double click
    // only while they come quickly, so that what they are on has to be selected before, which takes a while.
    public async Task PressAsync(Point at, RawInputModifiers modifiers = RawInputModifiers.None, MouseButton button = MouseButton.Left, int times = 1)
    {
        Point point = ToWindow(at);
        Window.MouseMove(point);
        // The second press of a double click has to come half a second after the first at the latest. What the first one does, such as
        // asking the renderer what is there, can take longer on a machine with too much to do, so the clock of the window stands still.
        System.Diagnostics.Stopwatch clock = FindClock();
        if (times > 1) clock.Stop();
        for (int i = 0; i < times; i++)
        {
            Window.MouseDown(point, button, modifiers);
            Window.MouseUp(point, button, modifiers);
        }

        clock.Start();
        // A button that does nothing here ends the count of the clicks.
        Window.MouseDown(point, MouseButton.XButton1);
        Window.MouseUp(point, MouseButton.XButton1);
        await RenderAsync();
    }

    // The clock that the headless window takes the times of its input from.
    private System.Diagnostics.Stopwatch FindClock()
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object window = typeof(TopLevel).GetProperty("PlatformImpl", Any)!.GetValue(Window)!;
        return (System.Diagnostics.Stopwatch)window.GetType().GetField("_st", Any)!.GetValue(window)!;
    }

    public async Task PressBarAsync(PreviewAction action)
    {
        Button button = Bar.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Tag, action));
        Assert.That(button.IsEffectivelyEnabled, Is.True, action.ToString());
        HeadlessTestHelpers.Click(button, ticks: 3);
        await RenderAsync();
    }

    // The keys that the bar names for the action, for what has the focus.
    public async Task PressKeysAsync(PreviewAction action)
    {
        KeyGesture keys = PreviewSelectionBar.GetGesture(action)!;
        await PressKeyAsync(keys.Key, (RawInputModifiers)keys.KeyModifiers);
    }

    // The first of the keys that the platform has for what a text box does.
    public Task PressKeysAsync(Func<PlatformHotkeyConfiguration, List<KeyGesture>> find)
    {
        KeyGesture keys = find(Application.Current!.PlatformSettings!.HotkeyConfiguration)[0];
        return PressKeyAsync(keys.Key, (RawInputModifiers)keys.KeyModifiers);
    }

    public async Task PressKeyAsync(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        await RenderAsync();
    }

    public async Task TypeAsync(string text)
    {
        foreach (char letter in text) Window.KeyTextInput(letter.ToString());
        await RenderAsync();
    }

    public async Task ChooseInMenuAsync(PreviewAction action)
    {
        Menu.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, action))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        Menu.Hide();
        await RenderAsync();
    }

    public void Dispose()
    {
        foreach (Popup popup in Window.OpenedPopups.ToArray()) popup.Close();
        Window.Close();
    }

    // The middle of the default text is within a letter in any font.
    public static TextBlock Text(string text = "AVIVA", float size = 96, float x = 0, float y = 0)
    {
        var block = new TextBlock { Text = { Value = text }, Size = { Value = size } };
        ((TransformGroup)block.Transform.Value!).Children.Add(new TranslateTransform(x, y));
        return block;
    }

    public static RectShape Rect(float width, float height, float x = 0, float y = 0, Brush? fill = null)
    {
        var shape = new RectShape { Width = { Value = width }, Height = { Value = height }, Fill = { Value = fill ?? new SolidColorBrush(Colors.SteelBlue) } };
        ((TransformGroup)shape.Transform.Value!).Children.Add(new TranslateTransform(x, y));
        return shape;
    }

    // An image of one color, in a file of the project's folder.
    public static SourceImage Picture(int width, int height, SKColor color, FrameFit fit = FrameFit.None)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string path = Path.Combine(TestShell.NewWorkspace("pictures"), $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, data.ToArray());
        return new SourceImage { Source = { Value = ImageSource.Open(path) }, FrameFit = { Value = fit } };
    }
}
