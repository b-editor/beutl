using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The bars that show how far work is are 2 to 4 px high in many places.
[TestFixture, NonParallelizable]
public sealed class ThinProgressBarTests
{
    [AvaloniaTest]
    public void The_part_that_is_done_can_be_told_from_the_rest_in_every_theme([Values(2, 3, 4)] int height)
    {
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var bar = new ProgressBar { Width = 200, Height = height, MinHeight = 0, Value = 50, VerticalAlignment = VerticalAlignment.Top };
        var window = new Window { Content = new Border { Padding = new Thickness(10), Child = bar }, Width = 220, Height = 40 };
        try
        {
            window.Show();
            Assert.Multiple(() =>
            {
                foreach (ThemeVariant theme in ThemePixels.Themes)
                {
                    Application.Current!.RequestedThemeVariant = theme;
                    AssertShowsProgress(window, bar, $"{theme} {height}");
                }
            });
        }
        finally
        {
            window.Close();
        }
    }

    // High contrast fills a row that is selected or pointed at with the color of the part that is done.
    [AvaloniaTest]
    public async Task The_part_that_is_done_shows_on_a_project_that_is_selected_or_pointed_at()
    {
        ViewConfig config = TestShell.Configuration.ViewConfig;
        await TestReset.ResetShellAsync();
        string[] recent = [.. config.RecentProjects];
        bool expanded = config.IsProjectListExpanded.Value;
        config.RecentProjects.Clear();
        config.IsProjectListExpanded.Value = true;
        ProjectListViewModel list = TestShell.MainViewModel.ProjectList;
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var view = new ProjectListView { DataContext = list };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        List<IDisposable> lines = [];
        try
        {
            foreach (string name in (string[])["progress-other", "progress-selected"])
                await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace(name));
            HeadlessTestHelpers.Settle();
            lines.AddRange(list.Items.Select(KeepProgress));
            window.Show();
            HeadlessTestHelpers.Render(2);
            ListBoxItem[] rows = [.. view.GetVisualDescendants().OfType<ListBoxItem>().Where(row => row.DataContext is RecentProjectItem)];
            ListBoxItem selected = rows.Single(row => row.IsSelected);
            ListBoxItem other = rows.Single(row => !row.IsSelected);
            Assert.Multiple(() =>
            {
                foreach (ThemeVariant theme in (ThemeVariant[])[.. ThemePixels.Themes, ThemeVariant.Light])
                {
                    Application.Current!.RequestedThemeVariant = theme;
                    window.MouseMove(new Point(150, 590));
                    AssertShowsProgress(window, Bar(selected), $"{theme}, selected");
                    AssertShowsProgress(window, Bar(other), $"{theme}, not selected");
                    window.MouseMove(other.TranslatePoint(new Point(100, other.Bounds.Height / 2), window)!.Value);
                    AssertShowsProgress(window, Bar(other), $"{theme}, pointed at");
                    Assert.That(other.IsPointerOver, $"{theme}");
                }
            });
        }
        finally
        {
            foreach (IDisposable line in lines)
                line.Dispose();
            window.Close();
            view.DataContext = null;
            await TestReset.ResetShellAsync();
            config.RecentProjects.Replace(recent);
            config.IsProjectListExpanded.Value = expanded;
            HeadlessTestHelpers.Settle();
        }

        static ProgressBar Bar(ListBoxItem row) => row.GetVisualDescendants().OfType<ProgressBar>().Single();
    }

    // The rows of the start screen are filled as those of the sidebar, its tiles are not. This reads the brush, as the frame of a
    // view of the shell can't be captured everywhere (EditorHostFallbackTests).
    [AvaloniaTest]
    public async Task The_part_that_is_done_shows_on_a_row_of_the_start_screen_that_is_pointed_at([Values] RecentProjectsLayout layout)
    {
        ViewConfig config = TestShell.Configuration.ViewConfig;
        await TestReset.ResetShellAsync();
        string[] recent = [.. config.RecentProjects];
        RecentProjectsLayout oldLayout = config.RecentProjectsLayout.Value;
        string file = Path.Combine(TestShell.NewWorkspace("progress-start"), "progress-start.bep");
        await File.WriteAllTextAsync(file, "{}");
        config.RecentProjects.Replace([file]);
        config.RecentProjectsLayout.Value = layout;
        using ThemeVariantScope scope = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        IDisposable? line = null;
        try
        {
            window.Show();
            ListBox list = view.FindControl<ListBox>("recentList")!;
            await HeadlessTestHelpers.WaitUntilAsync(() => list.GetRealizedContainers().Any(), TestLimits.Hang);
            ListBoxItem row = list.GetRealizedContainers().OfType<ListBoxItem>().Single();
            line = KeepProgress((RecentProjectItem)row.DataContext!);
            window.MouseMove(new Point(1, 1));
            HeadlessTestHelpers.Render(2);
            ProgressBar bar = row.GetVisualDescendants().OfType<ProgressBar>().Single();
            Assert.That(ColorOf(bar.Foreground), Is.EqualTo(ColorOf("AccentBrush")));

            window.MouseMove(row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value);
            HeadlessTestHelpers.Render(2);
            Assert.That(row.IsPointerOver);
            Assert.That(ColorOf(bar.Foreground), Is.EqualTo(ColorOf(layout == RecentProjectsLayout.List ? "OnAccentBrush" : "AccentBrush")));
        }
        finally
        {
            line?.Dispose();
            window.Close();
            view.DataContext = null;
            await TestReset.ResetShellAsync();
            config.RecentProjects.Replace(recent);
            config.RecentProjectsLayout.Value = oldLayout;
            HeadlessTestHelpers.Settle();
        }

        Color ColorOf(object? brush) =>
            ((ISolidColorBrush)(brush is string key ? window.FindResource(FluentAvaloniaTheme.HighContrastTheme, key) : brush)!).Color;
    }

    // ProjectSyncOverview reads in the background how the projects are, and the list then puts what it says in place of this line.
    private static IDisposable KeepProgress(RecentProjectItem item)
    {
        var line = new ProjectSyncLine("Receiving", Progress: 0.5);
        IDisposable kept = item.Sync.Subscribe(_ => item.Sync.Value = line);
        return Disposable.Create(() =>
        {
            kept.Dispose();
            item.Sync.Value = null;
        });
    }

    // The bar is half done.
    private static void AssertShowsProgress(Window window, ProgressBar bar, string context)
    {
        HeadlessTestHelpers.Render(2);
        using WriteableBitmap frame = window.CaptureRenderedFrame()!;
        Point origin = bar.TranslatePoint(default, window)!.Value;
        (int, int, int)[] done = Column(0.25);
        (int, int, int)[] rest = Column(0.75);
        (int, int, int) around = Pixel(0.75, -2);
        TestContext.Out.WriteLine($"{context}: done {string.Join(' ', done)} | rest {string.Join(' ', rest)} | around {around}");
        Assert.That(done.Distinct().Count(), Is.EqualTo(1), $"{context}: the part that is done fills the bar.");
        Assert.That(done[0], Is.Not.EqualTo(around), $"{context}: the part that is done shows.");
        Assert.That(rest, Has.None.EqualTo(done[0]), $"{context}: the rest has another color.");
        Assert.That(rest, Has.Some.Not.EqualTo(around), $"{context}: the track shows.");

        (int, int, int)[] Column(double at) => [.. Enumerable.Range(0, (int)bar.Bounds.Height).Select(y => Pixel(at, y))];

        (int, int, int) Pixel(double at, int y) =>
            HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)(origin.X + bar.Bounds.Width * at), (int)Math.Round(origin.Y) + y));
    }
}
