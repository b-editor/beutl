using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of a scene in a window of its own (#5306) for the pull request, in English.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class SceneWindowsCaptureTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private CultureInfo? _culture;
    private CultureInfo? _uiCulture;

    [SetUp]
    public void UseEnglish()
    {
        (_culture, _uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
    }

    [TearDown]
    public void PutTheCultureBack() =>
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture!, _uiCulture!);

    [AvaloniaTest]
    public async Task Capture_the_scene_list()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window window = Size(windows.WindowOf(windows[0]));
        await TwoMainWindows.OpenProjectAsync(windows[0], WriteProject());
        EditorService editors = windows[0].EditorService;
        editors.ActivateTabItem(editors.TabItems[0].Context.Value.Object);
        // One row has its window, and the main window keeps the other two.
        editors.Detach(editors.TabItems[2]);
        HeadlessTestHelpers.Settle();

        TitleBreadcrumbBar bar = MainWindows.FindMainView(window)!.TitleBreadcrumbBar;
        Button fileButton = bar.FindControl<Button>("FileButton")!;
        fileButton.Flyout!.ShowAt(fileButton);
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, "scene-list.png");
        fileButton.Flyout.Hide();
    }

    [AvaloniaTest]
    public async Task Capture_the_scene_menu()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window window = Size(windows.WindowOf(windows[0]));
        await TwoMainWindows.OpenProjectAsync(windows[0], WriteProject());
        Menu menu = MainWindows.FindMainView(window)!.FindControl<Menu>("MenuBar")!;
        MenuItem scene = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Strings.Scene));

        scene.Open();
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, "scene-menu.png");
        scene.Close();
    }

    [AvaloniaTest]
    public async Task Capture_a_main_window_beside_a_scene_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window main = Size(windows.WindowOf(windows[0]));
        await TwoMainWindows.OpenProjectAsync(windows[0], WriteProject());
        EditorService editors = windows[0].EditorService;
        editors.ActivateTabItem(editors.TabItems[0].Context.Value.Object);
        SceneInItsOwnWindow detached = editors.Detach(editors.TabItems[1])!;
        var window = (SceneWindow)detached.Window!;
        (window.Width, window.Height) = (1280, 760);
        DrawCaptionButtons(window);
        await Task.Delay(1000);
        HeadlessTestHelpers.Render(5);

        string left = ThemeCaptureTests.Capture(main, "main-window.png");
        string right = ThemeCaptureTests.Capture(window, "scene-window.png");
        Compose(Path.Combine(Path.GetDirectoryName(left)!, "main-and-scene-window.png"), [left, right]);
        CloseSceneWindows(editors);
    }

    // The project closed with two scenes in windows of their own, and opened again: both come back beside the main window.
    [AvaloniaTest]
    public async Task Capture_scene_windows_after_the_project_opened_again()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window main = Size(windows.WindowOf(windows[0]));
        string project = WriteProject();
        await TwoMainWindows.OpenProjectAsync(windows[0], project);
        EditorService editors = windows[0].EditorService;
        editors.ActivateTabItem(editors.TabItems[0].Context.Value.Object);
        foreach (EditorTabItem tab in editors.TabItems.Skip(1).ToArray())
            editors.Detach(tab);
        HeadlessTestHelpers.Settle();
        foreach (SceneInItsOwnWindow detached in editors.DetachedScenes)
            (detached.Window!.Width, detached.Window.Height) = (960, 600);
        HeadlessTestHelpers.Settle();

        await windows[0].ProjectService.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        await TwoMainWindows.OpenProjectAsync(windows[0], project);
        Assert.That(editors.DetachedScenes, Has.Count.EqualTo(2), "Both came back.");
        foreach (SceneInItsOwnWindow detached in editors.DetachedScenes)
            DrawCaptionButtons(detached.Window!);
        await Task.Delay(1000);
        HeadlessTestHelpers.Render(5);

        string left = ThemeCaptureTests.Capture(main, "reopened-main-window.png");
        string[] right =
        [
            .. editors.DetachedScenes.Select(
                (detached, index) =>
                    ThemeCaptureTests.Capture(detached.Window!, $"reopened-scene-window-{index + 1}.png")
            ),
        ];
        Compose(Path.Combine(Path.GetDirectoryName(left)!, "reopened-main-and-scene-windows.png"), [left, .. right]);
        CloseSceneWindows(editors);
    }

    // A project with a title sequence, an interview and a nested lower third, as a user would have.
    private static string WriteProject()
    {
        string folder = Path.Combine(
            TestShell.NewWorkspace($"scene-windows-capture-{Guid.NewGuid():N}"),
            "Summer trailer"
        );
        var project = new Project { Uri = UriHelper.CreateFromPath(Path.Combine(folder, "Summer trailer.bep")) };
        foreach (string name in new[] { "Opening", "Interview", "Lower third" })
        {
            var scene = new Scene(1920, 1080, name)
            {
                Uri = UriHelper.CreateFromPath(Path.Combine(folder, name, $"{name}.scene")),
                Duration = { Value = MediaTime.FromSeconds(30) },
            };
            CoreSerializer.StoreToUri(scene, scene.Uri);
            project.Items.Add(scene);
        }

        CoreSerializer.StoreToUri(project, project.Uri);
        return project.Uri.LocalPath;
    }

    private static void CloseSceneWindows(EditorService editors)
    {
        foreach (SceneInItsOwnWindow scene in editors.DetachedScenes.ToArray())
            scene.Window?.Close();
        HeadlessTestHelpers.Settle();
    }

    // Without the notices of the start, which have nothing to do with the windows.
    private static Window Size(Window window)
    {
        if (MainWindows.FindMainView(window) is { } view)
            view.NotificationPanel.IsVisible = false;
        (window.Width, window.Height) = (1280, 760);
        HeadlessTestHelpers.Settle();
        return window;
    }

    // The headless platform draws no window chrome, and the title bar of the window of a scene leaves room for the Windows
    // caption buttons. These are drawn into the capture, not a real window's.
    private static void DrawCaptionButtons(Window window)
    {
        if (!OperatingSystem.IsWindows() || OverlayLayer.GetOverlayLayer(window) is not { } layer)
            return;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Height = 40 };
        foreach (string glyph in new[] { "", "", "" })
        {
            buttons.Children.Add(
                new Button
                {
                    Theme = (ControlTheme)window.FindResource("FluentDrawnCaptionButton")!,
                    Content = glyph,
                    Height = 40,
                }
            );
        }

        Canvas.SetRight(buttons, 0);
        Canvas.SetTop(buttons, 0);
        layer.Children.Add(buttons);
    }

    // The pictures side by side, from left to right.
    private static void Compose(string output, string[] inputs)
    {
        SKBitmap[] pictures = [.. inputs.Select(static input => SKBitmap.Decode(input))];
        const int Gap = 24;
        using var composed = new SKBitmap(
            pictures.Sum(static picture => picture.Width) + (Gap * (pictures.Length + 1)),
            pictures.Max(static picture => picture.Height) + (Gap * 2)
        );
        using (var canvas = new SKCanvas(composed))
        {
            canvas.Clear(new SKColor(0x3A, 0x4A, 0x5C));
            int x = Gap;
            foreach (SKBitmap picture in pictures)
            {
                canvas.DrawBitmap(picture, x, Gap);
                x += picture.Width + Gap;
                picture.Dispose();
            }
        }

        using SKData data = composed.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream stream = File.Create(output);
        data.SaveTo(stream);
        TestContext.Out.WriteLine($"Saved capture: {output}");
    }
}
