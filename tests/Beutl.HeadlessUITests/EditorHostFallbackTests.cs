using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.HeadlessUITests;

// Guards EditorHostFallback: its layout, its sync with RecentProjects, the pictures and the progress on the entry being
// opened. The width checks read layout bounds, not pixels: capturing the frame of an inflated shell view crashes the
// headless host on software Vulkan.
[TestFixture, NonParallelizable]
public class EditorHostFallbackTests
{
    private const double RailWidth = 256;
    private const double GridSideMargin = 16;

    private static ListBox RecentList(EditorHostFallback view) => view.FindControl<ListBox>("recentList")!;

    private static TabStrip LayoutTabs(EditorHostFallback view) => view.FindControl<TabStrip>("layoutTabs")!;

    private static string[] Shown(EditorHostFallback view)
        => [.. RecentList(view).Items.Cast<RecentProjectItem>().Select(x => x.FullName)];

    private static ListBoxItem Row(ListBox list, string path) => list.GetRealizedContainers().OfType<ListBoxItem>()
        .Single(item => ((RecentProjectItem)item.DataContext!).FullName == path);

    // Replaces the recent projects and the layout for the test, and puts them back when disposed.
    private sealed class RecentProjectsScope : IDisposable
    {
        private readonly ViewConfig _viewConfig = TestShell.Configuration.ViewConfig;
        private readonly string[] _files;
        private readonly RecentProjectsLayout _layout;

        public RecentProjectsScope(RecentProjectsLayout layout, params string[] files)
        {
            _files = [.. _viewConfig.RecentProjects];
            _layout = _viewConfig.RecentProjectsLayout.Value;
            _viewConfig.RecentProjectsLayout.Value = layout;
            _viewConfig.RecentProjects.Replace(files);
        }

        public void Dispose()
        {
            _viewConfig.RecentProjectsLayout.Value = _layout;
            _viewConfig.RecentProjects.Replace(_files);
        }
    }

    private static string[] CreateProjectFiles(string name, int count)
    {
        string directory = TestShell.NewWorkspace(name + "-" + Guid.NewGuid().ToString("N"));
        return Enumerable.Range(0, count)
            .Select(i =>
            {
                string folder = Path.Combine(directory, $"project{i}");
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, $"project{i}.bep");
                File.WriteAllText(file, "{}");
                return file;
            })
            .ToArray();
    }

    private static async Task WaitForItemsAsync(EditorHostFallback view)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () => RecentList(view).Items.Cast<RecentProjectItem>().All(item => item.Status.Value is not null));
        HeadlessTestHelpers.Render();
    }

    // The tiles after a project that goes move up to close the gap instead of jumping. A resize, which lays them out
    // in new lines, takes them straight there.
    [AvaloniaTest]
    public async Task Tiles_after_a_removed_project_move_up_and_a_resize_lays_them_out_at_once()
    {
        string[] files = CreateProjectFiles("recent-motion", 5);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            ListBox list = RecentList(view);
            ListBoxItem[] after = [.. files[1..].Select(file => Row(list, file))];
            await UntilMoving(after);
            Point[] before = [.. after.Select(tile => tile.Bounds.Position)];

            TestShell.Configuration.ViewConfig.RecentProjects.Remove(files[0]);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Shown(view).Contains(files[0]));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(after.Select(tile => tile.Bounds.Position), Is.Not.EqualTo(before));
                Assert.That(after.Where(ImplicitMotion.IsActive), Is.EquivalentTo(after), "A tile jumped to close the gap.");
            });

            await UntilMoving(after);
            before = [.. after.Select(tile => tile.Bounds.Position)];
            window.Width = 700;
            window.UpdateLayout();
            Assert.Multiple(() =>
            {
                Assert.That(after.Select(tile => tile.Bounds.Position), Is.Not.EqualTo(before));
                Assert.That(after.Where(ImplicitMotion.IsActive), Is.Empty, "A tile moved across on a resize.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        static Task UntilMoving(ListBoxItem[] tiles) => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return tiles.All(ImplicitMotion.IsActive);
        }, message: "The tiles did not start moving with their layout.");
    }

    [AvaloniaTest]
    public void The_sheet_takes_the_room_beside_the_rail_on_a_wide_window()
    {
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Control rail = view.FindControl<Control>("rail")!;
            ListBox list = RecentList(view);
            Assert.Multiple(() =>
            {
                Assert.That(rail.Bounds.Width, Is.EqualTo(RailWidth));
                Assert.That(list.TranslatePoint(default, view)!.Value.X, Is.EqualTo(RailWidth));
                Assert.That(list.Bounds.Width, Is.EqualTo(1200 - RailWidth));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(480)]
    public void The_rail_moves_above_the_sheet_on_a_narrow_window(int width)
    {
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = width, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Control rail = view.FindControl<Control>("rail")!;
            ListBox list = RecentList(view);
            Button createNew = view.FindControl<Button>("createNewButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(rail.Bounds.Width, Is.EqualTo(width));
                Assert.That(list.Bounds.Width, Is.EqualTo(width));
                Assert.That(list.TranslatePoint(default, view)!.Value.Y, Is.GreaterThanOrEqualTo(rail.Bounds.Bottom));
                Assert.That(list.Bounds.Height, Is.GreaterThan(0), "The sheet must keep room to scroll.");
                Assert.That(createNew.TranslatePoint(new Point(createNew.Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(width));
                Assert.That(LayoutTabs(view).TranslatePoint(new Point(LayoutTabs(view).Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(width));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A cell is at least 232 wide, and the cells of a row fill the list between its margins.
    [AvaloniaTest]
    [TestCase(1200, 3)]
    [TestCase(1600, 5)]
    [TestCase(480, 1)]
    public void The_grid_fills_each_row_with_frames_of_one_shape(int width, int columns)
    {
        string[] files = CreateProjectFiles("grid", 6);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = width, Height = 900 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);

            ListBox list = RecentList(view);
            ListBoxItem[] rows = [.. files.Select(file => Row(list, file))];
            double cellWidth = Math.Floor((list.Bounds.Width - (GridSideMargin * 2)) / columns);
            WideFramePanel frame = rows[0].GetVisualDescendants().OfType<WideFramePanel>().Single();
            int firstRow = rows.Count(row => row.Bounds.Y == rows[0].Bounds.Y);
            Assert.Multiple(() =>
            {
                Assert.That(firstRow, Is.EqualTo(columns));
                Assert.That(rows.Select(row => row.Bounds.Width), Is.All.EqualTo(cellWidth));
                Assert.That(frame.Bounds.Height, Is.EqualTo(frame.Bounds.Width * 9 / 16).Within(1));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // #6681: high contrast fills a row that is selected or pointed at with the color of the selection, on which the folder,
    // the status and what stands about other computers can hardly be read. The tiles have no fill and keep their colors.
    [AvaloniaTest]
    public async Task The_texts_of_a_project_follow_its_row_in_high_contrast([Values] RecentProjectsLayout layout)
    {
        await TestReset.ResetShellAsync();
        string[] files = CreateProjectFiles("row-colors", 7);
        string missing = Path.Combine(Path.GetDirectoryName(files[0])!, "missing.bep");
        using var recent = new RecentProjectsScope(layout, [.. files, missing]);
        using ThemeVariantScope scope = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        // Room for every row or tile, so that each can be pointed at.
        var window = new Window { Content = view, Width = layout == RecentProjectsLayout.List ? 480 : 1200, Height = 1000 };
        var held = new List<IDisposable>();
        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            ListBox list = RecentList(view);
            RecentProjectItem Item(int index) => (RecentProjectItem)Row(list, files[index]).DataContext!;

            held.Add(Keep(Item(1).IsLocalCopy, true));
            held.Add(Keep(Item(2).Sync, new ProjectSyncLine("Sent", Icon.Checkmark)));
            held.Add(Keep(Item(3).Sync, new ProjectSyncLine("New from another computer", Icon.ArrowDownload, IsNew: true)));
            held.Add(Keep(Item(4).IsLocalCopy, true));
            held.Add(Keep(Item(4).Sync, new ProjectSyncLine("Changed on both computers", Icon.Warning, IsCaution: true)));
            view.SetValue(EditorHostFallback.OpeningFileProperty, Item(5).OpeningKey);
            held.Add(Keep(Item(6).HasNoThumbnail, false));
            held.Add(Keep(Item(6).ShowRemotePlaceholder, true));
            HeadlessTestHelpers.Render(4);
            FrameClock.SkipMotion(window);

            ListBoxItem[] rows = RowTextColors.Rows(list);
            Assert.That(rows, Has.Length.EqualTo(files.Length + 1));
            RowTextColors.Capture(list, Row(list, files[1]), Row(list, files[4]), nameof(EditorHostFallbackTests),
                layout == RecentProjectsLayout.List ? "start-screen" : "start-screen-tiles");

            RowTextColors.AssertColors(list, rows, BrushOf, fills: layout == RecentProjectsLayout.List);
        }
        finally
        {
            held.ForEach(subscription => subscription.Dispose());
            window.Close();
            view.DataContext = null;
            await TestReset.ResetShellAsync();
            HeadlessTestHelpers.Settle();
        }

        static string? BrushOf(ListBoxItem row, Control mark)
        {
            if (mark.FindAncestorOfType<ProjectSyncLineView>() is { DataContext: ProjectSyncLine line })
                return line.IsNew ? "AccentTextBrush" : line.IsCaution ? "WarningBrush" : "TextSecondaryBrush";

            return mark switch
            {
                FluentIcon { Icon: Icon.VideoClip } => "TextFaintBrush",
                FluentIcon { Icon: Icon.CloudArrowDown } => "AccentTextBrush",
                TextBlock text when text.Text == ((RecentProjectItem)row.DataContext!).Name => null,
                // The folder, the status, and the mark and label of a copy of one in the cloud.
                _ => "TextSecondaryBrush",
            };
        }

        // The list reads its entries and what other computers have in the background, which would put that in place of this.
        static IDisposable Keep<T>(ReactivePropertySlim<T> property, T value)
        {
            property.Value = value;
            return property.Subscribe(_ => property.Value = value);
        }
    }

    // Regression: replacing the whole list with a different item count must keep the view in sync.
    [AvaloniaTest]
    public void Recent_list_follows_whole_list_replacements()
    {
        IListProperty<string> recentProjects = TestShell.Configuration.ViewConfig.RecentProjects;
        string[] original = [.. recentProjects];
        string directory = Path.Combine(Path.GetTempPath(), "beutl-recent-projects");
        string a = Path.Combine(directory, "a.bep");
        string b = Path.Combine(directory, "b.bep");
        string c = Path.Combine(directory, "c.bep");
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();

            void AssertShows(params string[] expected)
            {
                HeadlessTestHelpers.Render();
                Assert.That(Shown(view), Is.EqualTo(expected));
            }

            recentProjects.Clear();
            recentProjects.AddRange(new[] { a, b });
            AssertShows(a, b);

            recentProjects.Replace(Array.Empty<string>());
            AssertShows();

            recentProjects.Replace([a, b, c]);
            AssertShows(a, b, c);

            recentProjects.Replace([c]);
            AssertShows(c);
        }
        finally
        {
            recentProjects.Replace(original);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The file system's access times would not do: most Windows volumes do not update them.
    [AvaloniaTest]
    public void The_project_opened_last_comes_first()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] files = CreateProjectFiles("order", 3);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(Shown(view), Is.EqualTo(files));

            viewConfig.UpdateRecentProject(files[2]);
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(new[] { files[2], files[0], files[1] }));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Only_the_most_recent_projects_are_shown()
    {
        string directory = Path.Combine(Path.GetTempPath(), "beutl-recent-many");
        string[] files = [.. Enumerable.Range(0, RecentProjectsFeed.MaxShownProjects + 5)
            .Select(i => Path.Combine(directory, $"p{i}.bep"))];
        using var recent = new RecentProjectsScope(RecentProjectsLayout.List, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(files.Take(RecentProjectsFeed.MaxShownProjects)));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Scenes_opened_on_their_own_are_not_listed()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] savedFiles = [.. viewConfig.RecentFiles];
        string project = CreateProjectFiles("only-projects", 1)[0];
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, project);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            viewConfig.RecentFiles.Replace([Path.ChangeExtension(project, ".scene"), project]);
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(new[] { project }));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            viewConfig.RecentFiles.Replace(savedFiles);
        }
    }

    [AvaloniaTest]
    [TestCase(RecentProjectsLayout.Grid)]
    [TestCase(RecentProjectsLayout.List)]
    public async Task A_saved_picture_replaces_the_placeholder(RecentProjectsLayout layout)
    {
        string[] files = CreateProjectFiles("picture", 2);
        using (var picture = new Bitmap(320, 180))
        {
            ProjectThumbnailService.Save(picture, files[0]);
        }

        using var recent = new RecentProjectsScope(layout, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            ListBox list = RecentList(view);
            Image Picture(string file) => Row(list, file).GetVisualDescendants().OfType<Image>().Single();
            RecentProjectItem Item(string file) => (RecentProjectItem)Row(list, file).DataContext!;
            Assert.Multiple(() =>
            {
                Assert.That(Picture(files[0]).Source, Is.Not.Null);
                Assert.That(Item(files[0]).HasNoThumbnail.Value, Is.False);
                Assert.That(Picture(files[1]).Source, Is.Null);
                Assert.That(Item(files[1]).HasNoThumbnail.Value, Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_layout_choice_is_kept_and_keeps_the_entries()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] files = CreateProjectFiles("layout", 2);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            ListBox list = RecentList(view);
            Assert.Multiple(() =>
            {
                Assert.That(list.Classes.Contains("grid"), Is.True);
                Assert.That(Row(list, files[0]).GetVisualDescendants().OfType<WideFramePanel>(), Is.Not.Empty);
            });

            LayoutTabs(view).SelectedIndex = 1;
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(viewConfig.RecentProjectsLayout.Value, Is.EqualTo(RecentProjectsLayout.List));
                Assert.That(list.Classes.Contains("grid"), Is.False);
                Assert.That(Shown(view), Is.EqualTo(files));
                Assert.That(Row(list, files[0]).GetVisualDescendants().OfType<WideFramePanel>(), Is.Empty);
                Assert.That(Row(list, files[0]).Bounds.Width, Is.EqualTo(list.Bounds.Width).Within(8));
                Assert.That(Row(list, files[0]).TranslatePoint(default, list)!.Value.Y, Is.LessThan(16));
            });

            var next = new EditorHostFallback { DataContext = TestShell.MainViewModel };
            Assert.Multiple(() =>
            {
                Assert.That(LayoutTabs(next).SelectedIndex, Is.EqualTo(1));
                Assert.That(RecentList(next).Classes.Contains("grid"), Is.False);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A project's close renews its picture behind the editor, so the next showing has to read it.
    [AvaloniaTest]
    public async Task The_pictures_are_let_go_while_hidden_and_read_again_when_shown()
    {
        string file = CreateProjectFiles("hidden", 1)[0];
        using (var picture = new Bitmap(320, 180))
        {
            ProjectThumbnailService.Save(picture, file);
        }

        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            RecentProjectItem shown = RecentList(view).Items.Cast<RecentProjectItem>().Single();
            Assert.That(shown.Thumbnail.Value, Is.Not.Null);

            view.IsVisible = false;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(RecentList(view).Items, Is.Empty);
                Assert.That(shown.Thumbnail.Value, Is.Null);
            });

            view.IsVisible = true;
            HeadlessTestHelpers.Render();
            await WaitForItemsAsync(view);
            Assert.That(RecentList(view).Items.Cast<RecentProjectItem>().Single().Thumbnail.Value, Is.Not.Null);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task An_entry_says_when_its_file_is_gone()
    {
        string file = CreateProjectFiles("gone", 1)[0];
        File.Delete(file);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            RecentProjectItem item = RecentList(view).Items.Cast<RecentProjectItem>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(item.IsMissing.Value, Is.True);
                Assert.That(item.Status.Value, Is.EqualTo(MessageStrings.FileDoesNotExist));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_project_goes_by_its_name()
    {
        string folder = Path.Combine(Path.GetTempPath(), "Trailer");
        using var project = new RecentProjectItem(Path.Combine(folder, "Trailer.bep"));
        Assert.Multiple(() =>
        {
            Assert.That(project.Name, Is.EqualTo("Trailer"));
            Assert.That(project.DirectoryName, Is.EqualTo(folder));
            Assert.That(project.HasNoThumbnail.Value, Is.False, "It is not known until the entry is read.");
        });
    }

    [AvaloniaTest]
    public async Task A_damaged_picture_counts_as_none()
    {
        string file = CreateProjectFiles("damaged", 1)[0];
        string picture = ProjectThumbnailService.GetPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(picture)!);
        File.WriteAllText(picture, "not a picture");

        using var item = new RecentProjectItem(file);
        await item.LoadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(item.Thumbnail.Value, Is.Null);
            Assert.That(item.IsMissing.Value, Is.False);
            Assert.That(item.Status.Value, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_recent_entry_menu_opens_with_its_items()
    {
        string file = CreateProjectFiles("menu", 1)[0];
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 640, Height = 480 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            ListBoxItem row = Row(RecentList(view), file);
            var menu = (FAMenuFlyout)row.ContextFlyout!;
            menu.ShowAt(row);
            HeadlessTestHelpers.Render();
            try
            {
                Assert.That(menu.IsOpen, Is.True);
                FAMenuFlyoutItem[] items = [.. menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];
                Assert.That(items.Select(item => item.Text), Is.EqualTo(new[]
                {
                    Strings.Open, Strings.RenameMenu, EditorHostFallback.FileManagerMenuHeader, Strings.Remove, Strings.DeleteFromDiskMenu,
                }));
                Assert.That(items.Select(item => item.Bounds.Height), Is.All.GreaterThan(0));
                Assert.That(items.Select(item => item.DataContext), Is.All.SameAs(row.DataContext), "The handlers read the entry from it.");
            }
            finally
            {
                menu.Hide();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void An_unbound_host_follows_its_windows_configuration_and_releases_the_old_source()
    {
        string[] files = CreateProjectFiles("configuration-source", 2);
        var first = new GlobalConfiguration();
        first.ViewConfig.RecentProjects.Add(files[0]);
        first.ViewConfig.RecentProjectsLayout.Value = RecentProjectsLayout.List;
        var second = new GlobalConfiguration();
        second.ViewConfig.RecentProjects.Add(files[1]);
        var view = new EditorHostFallback();
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        ControlConfiguration.SetConfiguration(window, first);
        Assert.That(LayoutTabs(view).SelectedIndex, Is.EqualTo(1));
        Assert.That(Shown(view), Is.Empty);
        try
        {
            window.Show();
            Assert.That(Shown(view), Is.EqualTo(new[] { files[0] }));
            ControlConfiguration.SetConfiguration(window, second);
            Assert.That(LayoutTabs(view).SelectedIndex, Is.Zero);
            Assert.That(Shown(view), Is.EqualTo(new[] { files[1] }));
            first.ViewConfig.RecentProjects.Add(files[1]);
            Assert.That(Shown(view), Is.EqualTo(new[] { files[1] }));

            ControlConfiguration.SetConfiguration(window, null);
            second.ViewConfig.RecentProjects.Add(files[0]);
            Assert.That(Shown(view), Is.Empty);
            Assert.That(LayoutTabs(view).SelectedIndex, Is.Zero);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_menu_shows_the_project_file_in_the_file_manager()
    {
        string[] files = CreateProjectFiles("file-manager", 2);
        File.Delete(files[1]);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var launched = new List<ProcessStartInfo>();
        var view = new EditorHostFallback
        {
            LaunchFileManagerAsync = startInfo =>
            {
                launched.Add(startInfo);
                return Task.FromResult(true);
            },
        };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        using var notifications = new NotificationCapture(TestShell.Notifications);

        ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        Beutl.Controls.ControlFonts.SetFonts(window, TestShell.FontManager);
        Beutl.Controls.ControlNotifications.SetNotifications(window, TestShell.Notifications);

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            async Task ShowInFileManager(string file)
            {
                ListBoxItem row = Row(RecentList(view), file);
                var menu = (FAMenuFlyout)row.ContextFlyout!;
                menu.ShowAt(row);
                HeadlessTestHelpers.Render();
                FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(x => x.Text == EditorHostFallback.FileManagerMenuHeader);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Hide();
                await HeadlessTestHelpers.WaitUntilAsync(() => launched.Count > 0 || notifications.All.Any());
            }

            await ShowInFileManager(files[0]);
            ProcessStartInfo expected = FileManagerLauncher.CreateStartInfo(files[0], isDirectory: false);
            Assert.That(launched.Select(x => (x.FileName, x.Arguments, Args: string.Join("|", x.ArgumentList))),
                Is.EqualTo(new[] { (expected.FileName, expected.Arguments, string.Join("|", expected.ArgumentList)) }));

            launched.Clear();
            await ShowInFileManager(files[1]);
            Assert.Multiple(() =>
            {
                Assert.That(launched, Is.Empty, "A project that is gone has nothing to show.");
                Assert.That(notifications.All.Select(x => x.Message), Does.Contain(MessageStrings.FileDoesNotExist));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(1200, false, RecentProjectsLayout.List)]
    [TestCase(480, false, RecentProjectsLayout.List)]
    [TestCase(1200, true, RecentProjectsLayout.List)]
    [TestCase(480, true, RecentProjectsLayout.List)]
    [TestCase(1200, false, RecentProjectsLayout.Grid)]
    [TestCase(480, true, RecentProjectsLayout.Grid)]
    public async Task A_click_shows_progress_only_on_the_opening_entry_until_completion(
        int width, bool fail, RecentProjectsLayout layout)
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(Path.GetTempPath(), "beutl-recent-opening-" + Guid.NewGuid().ToString("N"));
        string projectFile = Path.Combine(directory, "Opening project.bep");
        string otherFile = Path.Combine(directory, "Another project.bep");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        // Holds the open inside its transition. Neither file is a valid project, so a released open still
        // fails after the handlers, and the failing case fails in them.
        Func<string, Task> opening = _ =>
        {
            attempts++;
            started.TrySetResult();
            return release.Task;
        };
        Directory.CreateDirectory(directory);
        File.WriteAllText(projectFile, "{}");
        File.WriteAllText(otherFile, "{}");

        using var recent = new RecentProjectsScope(layout, projectFile, otherFile);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var host = new MainView { DataContext = TestShell.MainViewModel, Content = view };
        var window = new Window { Width = width, Height = 720 };
        TestShell.Project.Opening += opening;
        try
        {
            window.Show();
            window.Content = host;
            HeadlessTestHelpers.Render();
            ListBox list = RecentList(view);

            FAProgressRing Ring(string path) => Row(list, path).GetVisualDescendants()
                .OfType<FAProgressRing>().Single();

            void Click(string path)
            {
                ListBoxItem row = Row(list, path);
                Point point = row.TranslatePoint(new Point(24, row.Bounds.Height / 2), window)!.Value;
                TimelineTestHost.WaitForHitTest(window, row, point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }

            Assert.That(Ring(projectFile).IsVisible, Is.False);
            double originalRowHeight = Row(list, projectFile).Bounds.Height;
            Click(projectFile);
            await started.Task.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Render();

            var ring = Ring(projectFile);
            var openingRow = Row(list, projectFile);
            double ringLeft = ring.TranslatePoint(default, openingRow)!.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(view.OpeningFile, Is.EqualTo(projectFile));
                Assert.That(ring.IsEffectivelyVisible, Is.True);
                Assert.That(ring.IsIndeterminate, Is.True);
                Assert.That(openingRow.Bounds.Height, Is.EqualTo(originalRowHeight));
                Assert.That(Ring(otherFile).IsVisible, Is.False);
                if (layout == RecentProjectsLayout.List)
                {
                    Assert.That(ringLeft, Is.GreaterThanOrEqualTo(openingRow.Bounds.Width - 44));
                    Assert.That(ringLeft + ring.Bounds.Width, Is.LessThanOrEqualTo(openingRow.Bounds.Width));
                }
                else
                {
                    // In the middle of the frame, on a veil that keeps the picture from competing with it.
                    Assert.That(ringLeft + (ring.Bounds.Width / 2), Is.EqualTo(openingRow.Bounds.Width / 2).Within(1));
                    WideFramePanel frame = openingRow.GetVisualDescendants().OfType<WideFramePanel>().Single();
                    Assert.That(frame.GetVisualDescendants().OfType<Border>()
                        .Any(border => border.IsEffectivelyVisible
                            && border.Background is not null
                            && border.Bounds.Width >= frame.Bounds.Width - 1
                            && ReferenceEquals(border.GetVisualParent(), ring.GetVisualParent())), Is.True);
                }
            });

            // Another click must not move the indicator or start an overlapping open.
            Click(otherFile);
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(view.OpeningFile, Is.EqualTo(projectFile));

            // Recreating the containers through a layout change must preserve the active indicator.
            TabStrip layoutTabs = LayoutTabs(view);
            layoutTabs.SelectedIndex = 1 - layoutTabs.SelectedIndex;
            HeadlessTestHelpers.Render(2);
            Assert.That(Ring(projectFile).IsEffectivelyVisible, Is.True);
            Assert.That(Ring(otherFile).IsVisible, Is.False);
            layoutTabs.SelectedIndex = 1 - layoutTabs.SelectedIndex;
            HeadlessTestHelpers.Render(2);

            if (fail)
                release.TrySetException(new IOException("Project opening failed."));
            else
                release.TrySetResult();
            await WaitForOpeningToEndAsync(view);
            HeadlessTestHelpers.Render();
            Assert.That(list.GetVisualDescendants().OfType<FAProgressRing>()
                .All(control => !control.IsVisible && !control.IsIndeterminate), Is.True);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                await WaitForOpeningToEndAsync(view);
            }
            finally
            {
                TestShell.Project.Opening -= opening;
                window.Close();
                host.DataContext = null;
                HeadlessTestHelpers.Settle();
                await TestReset.ResetShellAsync();
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // The grid leaves room around its frames, and a click there must not open the entry selected before.
    [AvaloniaTest]
    public async Task A_click_beside_the_entries_opens_nothing()
    {
        await TestReset.ResetShellAsync();
        string file = CreateProjectFiles("beside", 1)[0];
        int attempts = 0;
        Func<string, Task> opening = _ =>
        {
            attempts++;
            return Task.CompletedTask;
        };

        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var host = new MainView { DataContext = TestShell.MainViewModel, Content = view };
        var window = new Window { Width = 1200, Height = 720 };
        TestShell.Project.Opening += opening;
        try
        {
            window.Show();
            window.Content = host;
            HeadlessTestHelpers.Render();
            ListBox list = RecentList(view);
            list.SelectedIndex = 0;
            HeadlessTestHelpers.Render();

            Point beside = list.TranslatePoint(new Point(list.Bounds.Width - 8, list.Bounds.Height - 8), window)!.Value;
            TimelineTestHost.WaitForHitTest(window, list, beside);
            window.MouseDown(beside, MouseButton.Left);
            window.MouseUp(beside, MouseButton.Left);

            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Is.Zero);
                Assert.That(view.OpeningFile, Is.Null);
            });
        }
        finally
        {
            TestShell.Project.Opening -= opening;
            window.Close();
            host.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // A press that drags off its entry, or a right click for the menu, is no request to open.
    [AvaloniaTest]
    public async Task Only_a_left_click_that_ends_on_its_entry_opens_it()
    {
        await TestReset.ResetShellAsync();
        string[] files = CreateProjectFiles("click-off", 2);
        int attempts = 0;
        Func<string, Task> opening = _ =>
        {
            attempts++;
            return Task.CompletedTask;
        };

        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var host = new MainView { DataContext = TestShell.MainViewModel, Content = view };
        var window = new Window { Width = 1200, Height = 720 };
        TestShell.Project.Opening += opening;
        try
        {
            window.Show();
            window.Content = host;
            HeadlessTestHelpers.Render();
            ListBox list = RecentList(view);
            ListBoxItem first = Row(list, files[0]);
            ListBoxItem second = Row(list, files[1]);
            Point onFirst = HeadlessTestHelpers.Center(first, window);
            Point onSecond = HeadlessTestHelpers.Center(second, window);
            TimelineTestHost.WaitForHitTest(window, first, onFirst);
            TimelineTestHost.WaitForHitTest(window, second, onSecond);

            window.MouseDown(onFirst, MouseButton.Left);
            window.MouseMove(onSecond);
            window.MouseUp(onSecond, MouseButton.Left);
            window.MouseDown(onFirst, MouseButton.Right);
            window.MouseUp(onFirst, MouseButton.Right);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(attempts, Is.Zero);
                Assert.That(view.OpeningFile, Is.Null);
            });
        }
        finally
        {
            TestShell.Project.Opening -= opening;
            window.Close();
            host.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Enter_opens_the_selected_entry()
    {
        await TestReset.ResetShellAsync();
        string file = CreateProjectFiles("enter", 1)[0];
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> opening = path =>
        {
            started.TrySetResult(path);
            return Task.CompletedTask;
        };

        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var host = new MainView { DataContext = TestShell.MainViewModel, Content = view };
        var window = new Window { Width = 1200, Height = 720 };
        TestShell.Project.Opening += opening;
        try
        {
            window.Show();
            window.Content = host;
            HeadlessTestHelpers.Render();
            ListBox list = RecentList(view);
            list.SelectedIndex = 0;
            HeadlessTestHelpers.Render();

            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

            Assert.That(await started.Task.WaitAsync(TestLimits.Hang), Is.EqualTo(file));
            await WaitForOpeningToEndAsync(view);
        }
        finally
        {
            TestShell.Project.Opening -= opening;
            window.Close();
            host.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task F2_renames_the_selected_entry()
    {
        await TestReset.ResetShellAsync();
        string file = CreateProjectFiles("rename", 1)[0];
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ProjectDiskRename rename = TestShell.MainViewModel.ProjectDiskRename;
        rename.PromptNewNameAsync = target =>
        {
            asked.TrySetResult(target.ProjectFile);
            return Task.FromResult<string?>(null);
        };

        using var recent = new RecentProjectsScope(RecentProjectsLayout.List, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var host = new MainView { DataContext = TestShell.MainViewModel, Content = view };
        var window = new Window { Width = 1200, Height = 720 };
        try
        {
            window.Show();
            window.Content = host;
            HeadlessTestHelpers.Render();
            ListBox list = RecentList(view);
            list.SelectedIndex = 0;
            HeadlessTestHelpers.Render();

            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F2 });

            Assert.That(await asked.Task.WaitAsync(TestLimits.Hang), Is.EqualTo(file));
        }
        finally
        {
            rename.PromptNewNameAsync = null;
            window.Close();
            host.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    private static async Task WaitForOpeningToEndAsync(EditorHostFallback view)
    {
        await TestLimits.UntilAsync(() => view.OpeningFile == null);
        Assert.That(view.OpeningFile, Is.Null, "The row must stop showing progress when opening ends.");
    }

    // While no project is active the start page lists projects still loaded in the background. Its Remove and Delete
    // from disk close such a project first, as the sidebar's do, and a deletion discards its unsaved edits (#4931).
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_start_page_closes_a_project_loaded_in_the_background_before_removing_it(bool deleteFromDisk)
    {
        await TestReset.ResetShellAsync();
        ProjectDiskDeletion deletion = TestShell.MainViewModel.ProjectDiskDeletion;
        Func<FAContentDialog, Task<FAContentDialogResult>> confirm = deletion.ConfirmAsync;
        bool autoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        MainView? view = null;
        Window? window = null;
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            Project background = (await TestShell.Project.CreateProject(
                320, 180, new Rational(30), 44100, "start-background", TestShell.NewWorkspace("start-background")))!;
            string backgroundFile = background.Uri!.LocalPath;
            Beutl.ProjectSystem.Scene scene = background.Items.OfType<Beutl.ProjectSystem.Scene>().Single();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            scene.Duration.Value += MediaTime.FromSeconds(1);
            editor.HistoryManager.Commit();
            await TestShell.Project.CreateProject(
                320, 180, new Rational(30), 44100, "start-active", TestShell.NewWorkspace("start-active"));
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Project.Sessions.Find(backgroundFile), Is.Not.Null);
            deletion.ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary);

            view = new MainView { DataContext = TestShell.MainViewModel };
            window = new Window { Content = view, Width = 1200, Height = 800 };
            window.Show();
            HeadlessTestHelpers.Render();
            EditorHostFallback start = view.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            await WaitForItemsAsync(start);
            ListBoxItem row = Row(RecentList(start), backgroundFile);
            var menu = (FAMenuFlyout)row.ContextFlyout!;
            menu.ShowAt(row);
            HeadlessTestHelpers.Render();
            FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(x => x.Text == (deleteFromDisk ? Strings.DeleteFromDiskMenu : Strings.Remove));
            // For a deletion the unsaved edit cannot be saved, so only a close that discards it lets it go ahead.
            using (Beutl.Serialization.StorageWriteTransaction.InjectFaultsForTesting((_, path) =>
                   {
                       if (deleteFromDisk && path == scene.Uri!.LocalPath)
                           throw new IOException("Injected save failure.");
                   }))
            {
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Hide();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => TestShell.Project.Sessions.Find(backgroundFile) is null
                          && !TestShell.Configuration.ViewConfig.RecentProjects.Contains(backgroundFile),
                    message: "The project stayed loaded or listed.");
            }

            Assert.That(File.Exists(backgroundFile), Is.EqualTo(!deleteFromDisk));
        }
        finally
        {
            // The sidebar inside stops following the shared view model, which later tests select in.
            if (view is not null)
                view.DataContext = null;
            window?.Close();
            deletion.ConfirmAsync = confirm;
            EditViewModel.IsAutoSaveSuppressedForTesting = autoSaveSuppressed;
            await TestReset.ResetShellAsync();
        }
    }
}
