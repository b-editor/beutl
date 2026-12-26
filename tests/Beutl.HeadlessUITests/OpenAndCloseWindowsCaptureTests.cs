using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of New Window, Open in New Window and Close Window (#5305) for the pull request, in English.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class OpenAndCloseWindowsCaptureTests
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
    public async Task Capture_the_file_menu()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window window = Size(windows.WindowOf(windows[0]));
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("Summer trailer"));
        Menu menu = MainWindows.FindMainView(window)!.FindControl<Menu>("MenuBar")!;
        MenuItem file = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Strings.File));

        file.Open();
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, "file-menu.png");
        file.Close();
    }

    [AvaloniaTest]
    public async Task Capture_two_windows_side_by_side()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window first = Size(windows.WindowOf(windows[0]));
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("Summer trailer"));
        windows[0].MenuBar.NewWindow.Execute();
        HeadlessTestHelpers.Settle();
        Window second = Size(windows.WindowOf(windows.Adopt((MainViewModel)windows.Made[^1].DataContext!)));
        await TwoMainWindows.OpenProjectAsync(windows[1], TwoMainWindows.WriteProject("Interview cut"));
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);

        string left = ThemeCaptureTests.Capture(first, "window-left.png");
        string right = ThemeCaptureTests.Capture(second, "window-right.png");
        Compose(left, right, Path.Combine(Path.GetDirectoryName(left)!, "two-windows.png"));
    }

    [AvaloniaTest]
    public async Task Capture_the_menu_of_the_project_list()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel first = windows[0];
        Window window = Size(windows.WindowOf(first));
        await TwoMainWindows.OpenProjectAsync(first, TwoMainWindows.WriteProject("Interview cut"));
        string file = TwoMainWindows.WriteProject("Summer trailer");
        await TwoMainWindows.OpenProjectAsync(first, file);
        first.ProjectList.IsExpanded.Value = true;
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        ListBox list = window
            .GetVisualDescendants()
            .OfType<ProjectListView>()
            .Single()
            .FindControl<ListBox>("projectList")!;
        ListBoxItem? row = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                row = list.GetRealizedContainers()
                    .OfType<ListBoxItem>()
                    .FirstOrDefault(item => item.DataContext is RecentProjectItem entry && entry.FullName == file);
                return row is not null;
            },
            s_timeout
        );

        var menu = (FAMenuFlyout)row!.ContextFlyout!;
        menu.ShowAt(row);
        await Task.Delay(500);
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, "project-list-menu.png");
        menu.Hide();
    }

    // The real dialog, shown in the window that closes while the other one stays.
    [AvaloniaTest]
    public async Task Capture_the_question_about_exports_for_one_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, withKeys: true);
        MainViewModel closing = windows[0];
        Window window = Size(windows.WindowOf(closing));
        await TwoMainWindows.OpenProjectAsync(closing, TwoMainWindows.WriteProject("Summer trailer"));
        windows.StartExport(closing, "Summer trailer");

        window.Close();
        FAContentDialog? dialog = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return (dialog = window.GetVisualDescendants().OfType<FAContentDialog>().FirstOrDefault()) is not null;
            },
            s_timeout,
            "No question."
        );
        await Task.Delay(1000);
        HeadlessTestHelpers.Render(3);
        ThemeCaptureTests.Capture(window, "export-question-close-window.png");
        dialog!.Hide(FAContentDialogResult.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => !closing.IsClosing, s_timeout);
    }

    // Without the notices of the start, such as the question about telemetry, which have nothing to do with the windows.
    private static Window Size(Window window)
    {
        if (MainWindows.FindMainView(window) is { } view)
            view.NotificationPanel.IsVisible = false;
        (window.Width, window.Height) = (1280, 760);
        HeadlessTestHelpers.Settle();
        return window;
    }

    // Two windows of a desktop, next to each other on a plain background: the headless platform has no desktop to capture.
    private static void Compose(string left, string right, string output)
    {
        using SKBitmap first = SKBitmap.Decode(left),
            second = SKBitmap.Decode(right);
        const int Gap = 24;
        using var composed = new SKBitmap(
            first.Width + second.Width + (Gap * 3),
            Math.Max(first.Height, second.Height) + (Gap * 2)
        );
        using (var canvas = new SKCanvas(composed))
        {
            canvas.Clear(new SKColor(0x3A, 0x4A, 0x5C));
            canvas.DrawBitmap(first, Gap, Gap);
            canvas.DrawBitmap(second, first.Width + (Gap * 2), Gap);
        }

        using SKData data = composed.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream stream = File.Create(output);
        data.SaveTo(stream);
        TestContext.Out.WriteLine($"Saved capture: {output}");
    }
}
