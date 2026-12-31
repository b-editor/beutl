using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SkiaSharp;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The pages of the file tab, what they list, and what can be done with the files.
[TestFixture, NonParallelizable]
public sealed class FileBrowserPagesTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("beutl-files-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [AvaloniaTest]
    public async Task The_project_page_lists_media_by_kind_wherever_they_are()
    {
        Image("b.png");
        Image("photos", "a.png");
        Write("subtitles.srt");
        Write("notes.txt");
        using Scope scope = await OpenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(scope.Titles, Is.EqualTo(new[] { MissingMediaStrings.Image, Strings.Others }));
            Assert.That(scope.Listed, Is.EquivalentTo(new[] { "b.png", "a.png", "subtitles.srt" }));
        });

        scope.Browser.ProjectSort.Value = FileBrowserSort.Name;
        Assert.That(scope.Listed, Is.EqualTo(new[] { "a.png", "b.png", "subtitles.srt" }));
    }

    [AvaloniaTest]
    public async Task A_file_that_was_copied_here_last_comes_first()
    {
        string old = Image("old.png");
        string copied = Image("copied.png");
        DateTime now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(old, now.AddHours(-1));
        File.SetCreationTimeUtc(old, now.AddHours(-1));
        // A copy keeps the time of its last change.
        File.SetCreationTimeUtc(copied, now);
        File.SetLastWriteTimeUtc(copied, now.AddYears(-1));
        if (OperatingSystem.IsLinux())
            Assert.Ignore("Linux does not let a file's creation time be set.");
        using Scope scope = await OpenAsync();

        Assert.That(scope.Listed, Is.EqualTo(new[] { "copied.png", "old.png" }));
    }

    [AvaloniaTest]
    public async Task A_wide_tab_has_the_kinds_and_places_beside_the_files()
    {
        Image("a.png");
        Write("subtitles.srt");
        using Scope scope = await OpenAsync(width: 900);
        var navigation = scope.View.FindControl<Border>("Navigation")!;
        Assert.Multiple(() =>
        {
            Assert.That(navigation.IsVisible, Is.True);
            Assert.That(scope.View.FindControl<Border>("Tabs")!.IsVisible, Is.False);
            Assert.That(scope.Titles, Is.EqualTo(new string?[] { null }), "The files are one list without headings.");
        });

        scope.Click(Row(MissingMediaStrings.Image));
        Assert.That(scope.Listed, Is.EqualTo(new[] { "a.png" }));
        Assert.That(Row(MissingMediaStrings.Image).Classes, Does.Contain("selected"));

        scope.Click(Row(Strings.LocalFiles));
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places));

        scope.Window.Width = 400;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(navigation.IsVisible, Is.False);
            Assert.That(scope.View.FindControl<TabStrip>("PageTabs")!.SelectedIndex, Is.EqualTo(1));
        });

        Button Row(string text) => navigation.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Classes.Contains("navigation")
                && button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == text));
    }

    [AvaloniaTest]
    public async Task A_project_without_media_opens_on_this_device_until_it_has_some()
    {
        using Scope scope = await OpenAsync();
        var tabs = scope.View.FindControl<TabStrip>("PageTabs")!;
        Assert.Multiple(() =>
        {
            Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places));
            Assert.That(tabs.SelectedIndex, Is.EqualTo(1));
        });

        var json = new JsonObject();
        scope.Browser.WriteToJson(json);
        using (var reopened = new FileBrowserTabViewModel(CreateContext().Object))
        {
            reopened.ReadFromJson(json);
            await HeadlessTestHelpers.WaitUntilAsync(() => reopened.Page.Value == FileBrowserPage.Places);
        }

        Image("a.png");
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.MediaFileItems.Count == 1);
        HeadlessTestHelpers.Render(3);
        // A decoder that comes later has the media looked for again.
        var decoder = new Mock<IDecoderInfo>();
        decoder.Setup(x => x.VideoExtensions()).Returns([]);
        decoder.Setup(x => x.AudioExtensions()).Returns([]);
        TestShell.Decoders.Register(decoder.Object);
        try
        {
            HeadlessTestHelpers.Render(3);
            await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.MediaFileItems.Count == 1 && !scope.Browser.IsLoadingMediaFiles.Value);
            HeadlessTestHelpers.Render(3);
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder.Object);
        }

        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places), "The page does not change while it is looked at.");

        using (var reopened = new FileBrowserTabViewModel(CreateContext().Object))
        {
            reopened.ReadFromJson(json);
            await HeadlessTestHelpers.WaitUntilAsync(() => reopened.Groups.Value.Count == 1);
            Assert.That(reopened.Page.Value, Is.EqualTo(FileBrowserPage.Project));
        }
    }

    [AvaloniaTest]
    public async Task The_project_page_stays_when_it_is_chosen_without_media()
    {
        using Scope scope = await OpenAsync();
        scope.Click(scope.View.FindControl<TabStrip>("PageTabs")!.ContainerFromIndex(0)!);
        scope.Browser.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.Browser.IsLoadingMediaFiles.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Project));
        // The media are searched again once the watcher has started, and the empty state is hidden until that ends.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => scope.EmptyTitle == Strings.FileBrowser_NoMedia,
            message: $"The empty state was expected to say \"{Strings.FileBrowser_NoMedia}\".");

        // Also while the media are still looked for.
        using var early = new FileBrowserTabViewModel(CreateContext().Object);
        Assert.That(early.IsLoadingMediaFiles.Value, Is.True);
        early.ShowProject(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !early.IsLoadingMediaFiles.Value);
        HeadlessTestHelpers.Settle();
        Assert.That(early.Page.Value, Is.EqualTo(FileBrowserPage.Project));
    }

    [Test]
    [Platform("MacOSX")]
    [SupportedOSPlatform("macos")]
    public void The_volumes_of_a_Mac_are_those_that_Finder_shows()
    {
        string[] volumes = [.. MacOSVolumes.Find().Select(volume => volume.Path)];
        TestContext.Out.WriteLine(string.Join(", ", MacOSVolumes.Find()));
        Assert.Multiple(() =>
        {
            Assert.That(volumes, Does.Contain("/"));
            Assert.That(volumes, Has.All.Matches<string>(Directory.Exists));
            Assert.That(
                volumes.Select(Path.GetFileName),
                Has.None.StartsWith(".").And.None.EqualTo("Recovery").And.None.EqualTo("com.apple.TimeMachine.localsnapshots"));
        });
    }

    [AvaloniaTest]
    public async Task One_click_opens_a_place_in_the_column_which_has_the_headings_too()
    {
        using Scope scope = await OpenAsync(width: 900);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.Locations.Count > 0);
        HeadlessTestHelpers.Render(3);
        var column = scope.View.FindControl<Border>("Navigation")!;
        string?[] headings = [.. column.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.Classes.Contains("heading") && text.IsEffectivelyVisible).Select(text => text.Text)];
        Assert.That(headings, Is.EqualTo(new[] { Strings.Favorites, Strings.FileBrowser_Locations }), "Without shared folders there is no heading of them.");

        scope.Click(column.GetVisualDescendants().OfType<FileEntryControl>().Single(entry => entry.Item?.FullPath == _root));
        Assert.That(scope.Browser.RootPath.Value, Is.EqualTo(_root));
    }

    [AvaloniaTest]
    public async Task Folders_are_beside_each_other_where_files_are_tiles_and_there_is_room()
    {
        foreach (string name in (string[])["a", "b", "c", "d", "e"]) Directory.CreateDirectory(Path.Combine(_root, name));
        Write("f.txt");
        using Scope scope = await OpenAsync(width: 900, folder: true);
        Assert.That(CountRows(), Is.EqualTo(2), "900 px less the column have room for three.");

        FileEntryControl first = scope.View.FindEntry(Folder("a"));
        scope.Press(Key.Right, first);
        Assert.That(Selected, Is.EqualTo(new[] { "b" }));
        scope.Press(Key.Down, scope.View.FindEntry(Folder("b")));
        Assert.That(Selected, Is.EqualTo(new[] { "e" }));

        scope.Browser.ViewMode.Value = FileBrowserViewMode.List;
        HeadlessTestHelpers.Render(3);
        Assert.That(CountRows(), Is.EqualTo(5), "In a list they are rows like the files.");

        scope.Browser.ViewMode.Value = FileBrowserViewMode.Icon;
        scope.Window.Width = 400;
        HeadlessTestHelpers.Render(3);
        Assert.That(CountRows(), Is.EqualTo(5), "A narrow tab has room for one.");

        FileSystemItemViewModel Folder(string name) => scope.Browser.Items.Single(item => item.FileName == name);
        int CountRows() => scope.Browser.Items.Where(item => item.IsDirectory)
            .Select(item => scope.View.FindEntry(item).TranslatePoint(default, scope.View)!.Value.Y).Distinct().Count();
    }

    [AvaloniaTest]
    public async Task A_double_click_opens_a_file_in_its_app_where_the_user_wants_that()
    {
        string image = Image("a.png");
        IProperty<FileDoubleClickAction> action = TestShell.Configuration.EditorConfig.FileDoubleClickAction;
        using Scope scope = await OpenAsync(editor: "files-open", folder: true);
        var opened = new List<string>();
        scope.Browser.StartProcess = info => opened.Add(info.FileName);
        FileEntryControl entry = scope.View.FindEntry(scope.Browser.Items.Single());
        action.Value = FileDoubleClickAction.OpenWithDefaultApp;
        try
        {
            scope.DoubleClick(entry);
            Assert.That(opened, Is.EqualTo(new[] { image }));
            scope.Press(Key.Enter, entry);
            Assert.That(opened, Is.EqualTo(new[] { image, image }));
            Assert.That(((EditViewModel)scope.Browser.EditorContext).Scene.Children, Is.Empty);
        }
        finally
        {
            action.Value = FileDoubleClickAction.AddAtPlayhead;
        }
    }

    // A double click counts only when both clicks are on the same control.
    [AvaloniaTest]
    [TestCase(FileBrowserViewMode.Icon)]
    [TestCase(FileBrowserViewMode.List)]
    public async Task A_double_click_counts_when_the_picture_comes_in_between(FileBrowserViewMode mode)
    {
        string image = Image("a.png");
        IProperty<FileDoubleClickAction> action = TestShell.Configuration.EditorConfig.FileDoubleClickAction;
        using Scope scope = await OpenAsync(folder: true);
        scope.Browser.ViewMode.Value = mode;
        FileSystemItemViewModel item = scope.Browser.Items.Single();
        await HeadlessTestHelpers.WaitUntilAsync(() => item.Thumbnail.Value != null);
        Avalonia.Media.Imaging.Bitmap picture = item.Thumbnail.Value!;
        item.Thumbnail.Value = null;
        HeadlessTestHelpers.Render(3);
        var opened = new List<string>();
        scope.Browser.StartProcess = info => opened.Add(info.FileName);
        action.Value = FileDoubleClickAction.OpenWithDefaultApp;
        try
        {
            FileEntryControl entry = scope.View.FindEntry(item);
            Visual target = entry.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Single(image => image.Name == "PART_Image");
            HeadlessTestHelpers.DoubleClick(
                scope.Window, target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), scope.Window)
                    ?? throw new AssertionException("The picture has no place."), ticks: 3, afterFirst: () =>
                {
                    item.Thumbnail.Value = picture;
                    HeadlessTestHelpers.Render(3);
                });
            Assert.That(opened, Is.EqualTo(new[] { image }));
        }
        finally
        {
            action.Value = FileDoubleClickAction.AddAtPlayhead;
        }
    }

    [AvaloniaTest]
    public async Task The_device_tab_goes_back_to_the_folder_that_was_open()
    {
        Directory.CreateDirectory(Path.Combine(_root, "footage"));
        using Scope scope = await OpenAsync();
        var tabs = scope.View.FindControl<TabStrip>("PageTabs")!;

        scope.Click(tabs.ContainerFromIndex(1)!);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places));
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.Locations.Count > 0);
        HeadlessTestHelpers.Render(3);
        FileSystemItemViewModel project = scope.Browser.Locations[0];
        Assert.That(project.FullPath, Is.EqualTo(_root), "The folder of the project is the first location.");
        FileEntryControl place = scope.View.FindEntry(project);
        scope.DoubleClick(place, () => Assert.Multiple(() =>
        {
            Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places), "One click selects a place.");
            Assert.That(place.IsSelected, Is.True);
        }));
        Assert.That(scope.Browser.RootPath.Value, Is.EqualTo(_root), "Two open it.");

        scope.Click(tabs.ContainerFromIndex(0)!);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Project));
        scope.Click(tabs.ContainerFromIndex(1)!);
        Assert.That(scope.Browser.RootPath.Value, Is.EqualTo(_root));

        scope.Click(tabs.ContainerFromIndex(1)!);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places), "A click on the tab that is shown leaves the folder.");
        scope.Browser.RootPath.Value = _root;
        HeadlessTestHelpers.Render(3);
        scope.Press(Key.Enter, tabs.ContainerFromIndex(1)!);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places));
        scope.Browser.RootPath.Value = _root;
        HeadlessTestHelpers.Render(3);

        scope.Press(Key.Back, scope.View.FindEntry(scope.Browser.Items.Single(item => item.FileName == "footage")));
        Assert.That(scope.Browser.RootPath.Value, Is.EqualTo(Path.GetDirectoryName(_root)));
        scope.Click(scope.View.FindControl<Button>("HomeButton")!);
        Assert.That(scope.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Places));
    }

    [AvaloniaTest]
    public async Task The_tab_can_be_read_with_and_without_an_open_folder()
    {
        using Scope scope = await OpenAsync(folder: true);
        var bar = scope.View.GetVisualDescendants().OfType<FABreadcrumbBar>().First(bar => bar.IsEffectivelyVisible);
        AutomationPeer repeater = ControlAutomationPeer.CreatePeerForElement(bar.GetVisualDescendants().OfType<FAItemsRepeater>().Single());
        Assert.That(repeater.GetChildren(), Is.Not.Empty);
        RepeaterAutomationTests.ReadAll(scope.View);

        scope.Browser.ShowPlaces();
        repeater.GetChildren();
        HeadlessTestHelpers.Render(3);
        repeater.GetChildren();
        RepeaterAutomationTests.ReadAll(scope.View);
    }

    [AvaloniaTest]
    public async Task A_search_in_a_folder_looks_into_the_folders_in_it()
    {
        Write("take 1.txt");
        Write("day 1", "scene", "take 2.txt");
        Write("day 1", "other.txt");
        using Scope scope = await OpenAsync(editor: "files-search", folder: true);
        Assert.That(scope.Listed, Is.EqualTo(new[] { "day 1", "take 1.txt" }));

        scope.Browser.SearchText.Value = "take";
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.Browser.IsListing.Value && scope.Listed.Length == 2);
        Assert.That(scope.Listed, Is.EqualTo(new[] { "take 1.txt", "take 2.txt" }));

        // The found files stay up to date although their folders are not watched.
        scope.Browser.MoveToTrashAsync = path =>
        {
            File.Delete(path);
            return Task.FromResult(FileTrashResult.Moved);
        };
        await scope.Browser.DeleteItemAsync(scope.Browser.Groups.Value.SelectMany(group => group.Items).Single(item => item.FileName == "take 2.txt"));
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 1);
        Write("day 1", "take 3.txt");
        scope.Browser.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Contains("take 3.txt"));

        scope.Browser.SearchText.Value = "nothing";
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.Browser.IsListing.Value && scope.Listed.Length == 0);
        HeadlessTestHelpers.Render();
        Assert.That(scope.EmptyTitle, Is.EqualTo(string.Format(Strings.Library_NoResults, "nothing")));

        scope.Browser.SearchText.Value = string.Empty;
        HeadlessTestHelpers.Settle();
        Assert.That(scope.Listed, Is.EqualTo(new[] { "day 1", "take 1.txt" }));
    }

    [AvaloniaTest]
    public async Task Empty_pages_say_so_with_the_shared_empty_state()
    {
        string empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        using Scope scope = await OpenAsync();
        scope.Browser.ShowProject(null);
        HeadlessTestHelpers.Render(3);
        // The media are searched again once the watcher has started, and the empty state is hidden until that ends.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => scope.EmptyTitle == Strings.FileBrowser_NoMedia,
            message: $"The empty state was expected to say \"{Strings.FileBrowser_NoMedia}\".");
        Assert.That(scope.View.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ImportButton"), Is.True);

        foreach (FileBrowserViewMode mode in Enum.GetValues<FileBrowserViewMode>())
        {
            scope.Browser.ViewMode.Value = mode;
            scope.Browser.RootPath.Value = empty;
            HeadlessTestHelpers.Settle();
            Assert.That(scope.EmptyTitle, Is.EqualTo(Strings.FileBrowser_EmptyFolder), mode.ToString());
        }

        Image("a.png");
        scope.Browser.NavigateToHome();
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 1);
        HeadlessTestHelpers.Render();
        Assert.That(scope.EmptyTitle, Is.Null);
    }

    [AvaloniaTest]
    public async Task Found_files_and_their_order_follow_the_files()
    {
        string small = Write("take small.txt");
        File.WriteAllText(Write("take large.txt"), new string('x', 100));
        using Scope scope = await OpenAsync(folder: true);
        scope.Browser.FolderSort.Value = FileBrowserSort.Size;
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed is ["take large.txt", "take small.txt"]);
        File.WriteAllText(small, new string('x', 1000));
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed is ["take small.txt", "take large.txt"]);

        scope.Browser.SearchText.Value = "large";
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed is ["take large.txt"]);
        Write("other large.txt");
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 2);
    }

    [AvaloniaTest]
    public async Task Linked_folders_are_searched_once_and_not_without_end()
    {
        string outside = Directory.CreateTempSubdirectory("beutl-linked-").FullName;
        try
        {
            WriteImage(Path.Combine(outside, "linked.png"));
            Image("own", "a.png");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_root, "footage"), outside);
                Directory.CreateSymbolicLink(Path.Combine(outside, "back"), _root);
                Directory.CreateSymbolicLink(Path.Combine(_root, "own", "loop"), _root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Assert.Ignore("This system does not let the test make links.");
            }

            using Scope scope = await OpenAsync();
            Assert.That(scope.Browser.MediaFileItems.Select(item => item.FileName), Is.EquivalentTo(new[] { "a.png", "linked.png" }));
        }
        finally
        {
            foreach (string link in new[] { Path.Combine(_root, "footage"), Path.Combine(outside, "back"), Path.Combine(_root, "own", "loop") })
            {
                if (Directory.Exists(link)) Directory.Delete(link);
            }

            Directory.Delete(outside, recursive: true);
        }
    }

    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "Windows has no such permission.")]
    [UnsupportedOSPlatform("windows")]
    public async Task Files_are_found_in_a_folder_whose_parent_cannot_be_listed()
    {
        string file = Write("closed", "open", "a.txt");
        string open = Path.GetDirectoryName(file)!, closed = Path.GetDirectoryName(open)!;
        File.SetUnixFileMode(closed, UnixFileMode.UserExecute);
        try
        {
            if (Environment.IsPrivilegedProcess) Assert.Ignore("The permission does not hold for this user.");

            using var searcher = new FileSearcher(TestShell.Thumbnails, 10);
            searcher.Search(open, _ => true);
            await HeadlessTestHelpers.WaitUntilAsync(() => !searcher.IsSearching.Value);
            Assert.That(searcher.Items.Select(item => item.FileName), Is.EqualTo(new[] { "a.txt" }));
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [AvaloniaTest]
    public async Task The_order_is_offered_where_it_applies()
    {
        Write("a.txt");
        using Scope scope = await OpenAsync(folder: true);
        Button button = scope.View.FindControl<Button>("ViewModeButton")!;
        foreach ((FileBrowserViewMode mode, string search, bool sorts) in new[]
                 { (FileBrowserViewMode.List, "", true), (FileBrowserViewMode.Tree, "", false), (FileBrowserViewMode.Tree, "a", true) })
        {
            scope.Browser.ViewMode.Value = mode;
            scope.Browser.SearchText.Value = search;
            HeadlessTestHelpers.Render(3);
            scope.Click(button);
            Assert.That(scope.View.OpenedMenu!.Items.OfType<FAMenuFlyoutItemBase>().Any(item => item is FAMenuFlyoutItem { Text: var text } && text == Strings.FileBrowser_SortBy), Is.EqualTo(sorts));
            scope.View.OpenedMenu.Hide();
            HeadlessTestHelpers.Render(3);
        }
    }

    [AvaloniaTest]
    public async Task A_new_favorite_is_marked_as_the_open_folder_and_not_looked_into()
    {
        Write("a.txt");
        using Scope scope = await OpenAsync(width: 800, folder: true);
        scope.Browser.ToggleFavorite(_root);
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => scope.View.GetVisualDescendants().OfType<FileEntryControl>()
                .Any(entry => entry.Item?.FullPath == _root && entry.Classes.Contains("current")));
            Assert.That(scope.Browser.FavoriteItems.Single(item => item.FullPath == _root).Children, Is.Empty);
        }
        finally
        {
            scope.Browser.ToggleFavorite(_root);
        }
    }

    [AvaloniaTest]
    public async Task Clicks_and_keys_select_files()
    {
        foreach (string name in (string[])["1.txt", "2.txt", "3.txt", "4.txt"]) Write(name);
        using Scope scope = await OpenAsync(folder: true);
        scope.Browser.ViewMode.Value = FileBrowserViewMode.List;
        HeadlessTestHelpers.Render(3);

        scope.Click(Entry(0));
        Assert.That(Selected, Is.EqualTo(new[] { "1.txt" }));
        scope.Click(Entry(2), OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        Assert.That(Selected, Is.EquivalentTo(new[] { "1.txt", "3.txt" }));
        scope.Click(Entry(0));
        scope.Click(Entry(3), RawInputModifiers.Shift);
        Assert.That(Selected, Is.EqualTo(new[] { "1.txt", "2.txt", "3.txt", "4.txt" }));
        Assert.That(Entry(1).IsSelected, Is.True);

        scope.Click(Entry(1));
        Assert.That(Selected, Is.EqualTo(new[] { "2.txt" }), "A click on one of several selects it alone.");
        scope.Press(Key.Down, Entry(1));
        Assert.That(Selected, Is.EqualTo(new[] { "3.txt" }));
        scope.Press(Key.A, Entry(2), OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        Assert.That(Selected, Has.Length.EqualTo(4));

        scope.Browser.SearchText.Value = "2";
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 1);
        Assert.That(Selected, Is.EqualTo(Array.Empty<string>()).Or.EqualTo(new[] { "2.txt" }), "What is out of sight is not selected.");

        FileEntryControl Entry(int index) => scope.View.FindEntry(scope.Browser.Items[index]);
    }

    private string[] Selected => [.. _scope!.Browser.SelectedItems.Select(item => item.FileName)];

    [AvaloniaTest]
    public async Task Only_the_files_in_view_have_controls_and_details()
    {
        for (int i = 0; i < 600; i++) Write($"{i:000}.txt");
        using Scope scope = await OpenAsync(folder: true);
        FileEntryControl[] entries = [.. scope.View.GetVisualDescendants().OfType<FileEntryControl>().Where(entry => entry.IsEffectivelyVisible)];
        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Length.InRange(6, 200));
            Assert.That(scope.Browser.Items.Count(item => item.MediaInfoText.Value != null), Is.LessThan(200));
            Assert.That(scope.Listed, Has.Length.EqualTo(600));
        });

        ScrollViewer scroll = scope.View.FindControl<FilePage>("Files")!.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.ScrollToEnd();
        HeadlessTestHelpers.Render(5);
        Assert.That(scope.View.GetVisualDescendants().OfType<FileEntryControl>().Any(entry => entry.Item?.FileName == "599.txt"), Is.True);
    }

    [AvaloniaTest]
    [TestCase("button")]
    [TestCase("double click")]
    [TestCase("enter")]
    [TestCase("menu")]
    public async Task A_file_goes_to_the_playhead_without_a_drag(string way)
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("files-add")).Editor;
        string image = Path.Combine(Path.GetDirectoryName(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath)!, "picture.png");
        WriteImage(image);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
        using var scope = new Scope(new FileBrowserTabViewModel(editor), 400);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 1);
        HeadlessTestHelpers.Render(3);
        FileEntryControl entry = scope.View.FindEntry(scope.Browser.MediaFileItems.Single());

        switch (way)
        {
            case "button":
                scope.Hover(entry);
                scope.Click(entry.GetVisualDescendants().OfType<Button>().Single(button => button.IsVisible));
                break;
            case "double click":
                scope.DoubleClick(entry);
                break;
            case "enter":
                scope.Press(Key.Enter, entry);
                break;
            default:
                HeadlessTestHelpers.Click(scope.View.OpenMenu(entry).Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, "Add")), move: true);
                break;
        }

        await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
        Element element = editor.Scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(element.Objects.OfType<SourceImage>().Count(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Deleted_files_go_to_the_trash_without_a_question()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("files-trash")).Editor;
        string folder = Path.GetDirectoryName(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath)!;
        string first = Path.Combine(folder, "a.png"), second = Path.Combine(folder, "b.png");
        WriteImage(first);
        WriteImage(second);
        var trashed = new List<string>();
        using var scope = new Scope(new FileBrowserTabViewModel(editor), 400);
        scope.Browser.MoveToTrashAsync = path =>
        {
            trashed.Add(path);
            File.Delete(path);
            return Task.FromResult(FileTrashResult.Moved);
        };
        scope.Browser.ConfirmAsync = _ => throw new AssertionException("Nothing is asked.");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Listed.Length == 2);
        HeadlessTestHelpers.Render(3);

        FileEntryControl entry = scope.View.FindEntry(scope.Browser.MediaFileItems.First());
        scope.Click(entry);
        scope.Browser.SelectedItems.Clear();
        foreach (FileSystemItemViewModel item in scope.Browser.MediaFileItems) scope.Browser.SelectedItems.Add(item);
        scope.Press(Key.Delete, entry);

        await HeadlessTestHelpers.WaitUntilAsync(() => trashed.Count == 2);
        Assert.Multiple(() =>
        {
            Assert.That(trashed, Is.EquivalentTo(new[] { first, second }));
            Assert.That(notifications.Single().Message, Is.EqualTo(string.Format(Strings.FileBrowser_MovedItemsToTrash, 2)));
        });
    }

    [AvaloniaTest]
    public async Task What_is_in_a_deleted_folder_goes_to_the_trash_with_it()
    {
        Write("day 1", "a.txt");
        Write("day 10.txt");
        using Scope scope = await OpenAsync(editor: "files-nested", folder: true);
        var trashed = new List<string>();
        scope.Browser.MoveToTrashAsync = path =>
        {
            trashed.Add(Path.GetFileName(path));
            return Task.FromResult(FileTrashResult.Moved);
        };
        using var folder = new FileSystemItemViewModel(TestShell.Thumbnails, Path.Combine(_root, "day 1"), true);
        using var inside = new FileSystemItemViewModel(TestShell.Thumbnails, Path.Combine(_root, "day 1", "a.txt"), false);
        using var beside = new FileSystemItemViewModel(TestShell.Thumbnails, Path.Combine(_root, "day 10.txt"), false);
        await scope.Browser.DeleteItemsAsync([inside, folder, beside]);
        Assert.That(trashed, Is.EqualTo(new[] { "day 1", "day 10.txt" }));
    }

    [AvaloniaTest]
    public async Task A_file_that_cannot_go_to_the_trash_stays_and_nothing_is_offered()
    {
        string file = Write("a.txt");
        using Scope scope = await OpenAsync(editor: "files-locked", folder: true);
        scope.Browser.MoveToTrashAsync = _ => Task.FromResult(FileTrashResult.Failed);
        scope.Browser.ConfirmAsync = _ => throw new AssertionException("Nothing is asked.");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await scope.Browser.DeleteItemAsync(scope.Browser.Items.Single());
        Assert.That(File.Exists(file), Is.True);
        Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.OperationFailed));
    }

    [AvaloniaTest]
    public async Task A_place_that_is_dragged_leaves_its_folder_where_it_is()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var storage = new Mock<IStorageProvider>();
        var dragged = new TaskCompletionSource<IStorageFolder?>();
        storage.Setup(x => x.TryGetFolderFromPathAsync(It.IsAny<Uri>())).Returns(dragged.Task);
        using Scope scope = await OpenAsync(editor: "files-places", storage: storage.Object);
        scope.Browser.ShowPlaces();
        scope.Browser.SetUserFolders([(source, "Source", FluentIcons.Common.Icon.Folder), (target, "Target", FluentIcons.Common.Icon.Folder)]);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.Locations.Any(place => place.FullPath == target));
        HeadlessTestHelpers.Render(5);

        FileEntryControl[] rows = [.. scope.View.GetVisualDescendants().OfType<FileEntryControl>()
            .Where(row => row.Item?.FullPath == source || row.Item?.FullPath == target)];
        Assert.That(rows, Has.Length.EqualTo(2));
        var drop = CreateDrop(rows[1], source);
        await scope.WhileDraggingAsync(rows[0], dragged, () => rows[1].RaiseEvent(drop));
        Assert.That(drop.DragEffects, Is.EqualTo(DragDropEffects.None));
        Assert.That(Directory.Exists(source), Is.True);
        Assert.That(Directory.GetDirectories(target), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Files_dropped_on_places_are_copied_and_on_the_favorites_become_one()
    {
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string favorite = Directory.CreateDirectory(Path.Combine(_root, "favorite")).FullName;
        string file = Write("a.txt");
        string folder = Path.GetDirectoryName(Write("clips", "b.txt"))!;
        using Scope scope = await OpenAsync(editor: "files-drop");
        scope.Browser.ShowPlaces();
        scope.Browser.AddPathsToFavorites([favorite]);
        scope.Browser.SetUserFolders([(target, "Target", FluentIcons.Common.Icon.Folder)]);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.Locations.Any(place => place.FullPath == target));
        HeadlessTestHelpers.Render(5);

        try
        {
            Drop(target, file, folder);
            await HeadlessTestHelpers.WaitUntilAsync(() => File.Exists(Path.Combine(target, "clips", "b.txt")));
            Assert.That(File.Exists(Path.Combine(target, "a.txt")) && File.Exists(file) && Directory.Exists(folder), Is.True);

            Drop(favorite, folder);
            HeadlessTestHelpers.Settle();
            Assert.That(scope.Browser.Favorites, Does.Contain(folder));
            Assert.That(Directory.GetFileSystemEntries(favorite), Is.Empty);
        }
        finally
        {
            foreach (string path in new[] { favorite, folder }) if (scope.Browser.Favorites.Contains(path)) scope.Browser.ToggleFavorite(path);
        }

        void Drop(string place, params string[] paths)
        {
            FileEntryControl row = scope.View.GetVisualDescendants().OfType<FileEntryControl>().Single(row => row.Item?.FullPath == place);
            row.RaiseEvent(CreateDrop(row, paths));
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_replacement_that_fails_changes_nothing(bool move)
    {
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string old = Write("target", "a.txt"), file = Write("a.txt");
        File.WriteAllText(old, "old");
        using Scope scope = await OpenAsync(editor: "files-replace", folder: true);
        scope.Browser.ChooseConflictAsync = _ => Task.FromResult<FileConflictChoice?>(new FileConflictChoice(FileConflictAnswer.Replace, false));
        scope.Browser.MoveToTrashAsync = _ => Task.FromResult(FileTrashResult.Failed);
        using (var notifications = new NotificationCapture(TestShell.Notifications))
        {
            await scope.Browser.TransferFilesToDirectoryAsync([(file, false)], target, move);
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.OperationFailed));
        }

        CheckUnchanged();

        if (!move)
        {
            scope.Browser.MoveToTrashAsync = _ => throw new AssertionException("The copy comes first.");
            scope.Browser.CopyFile = (_, destination) =>
            {
                File.WriteAllText(destination, "part");
                throw new IOException("The disk is full.");
            };
            await scope.Browser.TransferFilesToDirectoryAsync([(file, false)], target, move);
            CheckUnchanged();
        }

        void CheckUnchanged()
        {
            Assert.That(Directory.GetFiles(target), Is.EqualTo(new[] { old }));
            Assert.That(File.ReadAllText(old), Is.EqualTo("old"));
            Assert.That(File.ReadAllText(file), Is.EqualTo("a.txt"));
        }
    }

    [AvaloniaTest]
    public async Task Copied_files_can_be_pasted_into_the_project_and_beside_themselves()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("files-paste")).Editor;
        string folder = Path.GetDirectoryName(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath)!;
        string source = Write("clip.txt");
        using var scope = new Scope(new FileBrowserTabViewModel(editor), 400);
        scope.Browser.RootPath.Value = _root;
        HeadlessTestHelpers.Render(3);
        RawInputModifiers command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

        FileEntryControl entry = scope.View.FindEntry(scope.Browser.Items.Single());
        scope.Click(entry);
        scope.Press(Key.C, entry, command);
        HeadlessTestHelpers.Settle();
        scope.Press(Key.V, entry, command);
        // The copy is there before the paste has let go of the project files, and a paste is refused while they are held.
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                if (!File.Exists(Path.Combine(_root, "clip (2).txt"))) return false;
                using IProjectFileWriteLease? write = editor.Workspace.TryBeginProjectFileWrite();
                return write is not null;
            },
            message: "The first paste was expected to make clip (2).txt and let go of the project files.");

        scope.Browser.NavigateToHome();
        HeadlessTestHelpers.Render(3);
        scope.View.FindControl<Button>("MenuButton")!.Focus();
        scope.Window.KeyPress(Key.V, command, PhysicalKey.V, "v");
        await HeadlessTestHelpers.WaitUntilAsync(() => File.Exists(Path.Combine(folder, "resources", "clip.txt")));
        Assert.That(File.Exists(source), Is.True);
    }

    [AvaloniaTest]
    public async Task A_taken_name_is_asked_about_in_a_menu()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("files-conflict")).Editor;
        string resources = Directory.CreateDirectory(Path.Combine(
            Path.GetDirectoryName(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath)!, "resources")).FullName;
        string[] sources = [.. ((string[])["a.txt", "b.txt", "c.txt"]).Select(name => Write(name))];
        foreach (string source in sources) File.WriteAllText(Path.Combine(resources, Path.GetFileName(source)), "old");
        using var scope = new Scope(new FileBrowserTabViewModel(editor), 400);
        var trashed = new List<string>();
        scope.Browser.MoveToTrashAsync = path =>
        {
            lock (trashed) trashed.Add(Path.GetFileName(path));
            File.Delete(path);
            return Task.FromResult(FileTrashResult.Moved);
        };

        // One is kept beside the old one, one replaces it, and closing the menu cancels all that is left.
        await AnswerAsync([sources[0]], menu => Choose(menu, FileConflictAnswer.KeepBoth));
        Assert.That(Read("a (2).txt"), Is.EqualTo("a.txt"));
        Assert.That(Read("a.txt"), Is.EqualTo("old"));
        await AnswerAsync([sources[1]], menu => Choose(menu, FileConflictAnswer.Replace));
        Assert.That(Read("b.txt"), Is.EqualTo("b.txt"));
        Assert.That(trashed, Is.EqualTo(new[] { "b.txt" }));
        await AnswerAsync([sources[2]], menu => menu.Hide());
        await AnswerAsync([sources[2]], menu => Choose(menu, FileConflictAnswer.Skip));
        Assert.That(Read("c.txt"), Is.EqualTo("old"));

        // One answer is enough for several.
        await AnswerAsync(sources, menu =>
        {
            var all = menu.Items.OfType<FAMenuFlyoutSubItem>().Single();
            Assert.That(all.Text, Is.EqualTo(string.Format(Strings.FileBrowser_ForAllFiles, 3)));
            RaiseClick(all.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, FileConflictAnswer.KeepBoth)));
            menu.Hide();
        });
        Assert.That(Directory.GetFiles(resources).Select(Path.GetFileName), Is.EquivalentTo(
            new[] { "a.txt", "a (2).txt", "a (3).txt", "b.txt", "b (2).txt", "c.txt", "c (2).txt" }));

        string Read(string name) => File.ReadAllText(Path.Combine(resources, name));

        async Task AnswerAsync(string[] files, Action<FAMenuFlyout> answer)
        {
            Task transfer = scope.Browser.TransferFilesToResourcesAsync(files.Select(file => (file, false)), move: false);
            HeadlessTestHelpers.Render(3);
            Assert.That(scope.View.OpenedMenu!.IsOpen, Is.True);
            answer(scope.View.OpenedMenu);
            await HeadlessTestHelpers.WaitUntilAsync(() => transfer.IsCompleted);
            await transfer;
        }

        static void Choose(FAMenuFlyout menu, FileConflictAnswer answer)
            => HeadlessTestHelpers.Click(menu.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, answer)), move: true);
    }

    [AvaloniaTest]
    public async Task A_shared_folder_that_is_missing_can_be_given_a_place()
    {
        string present = Directory.CreateDirectory(Path.Combine(_root, "stock")).FullName;
        string moved = Directory.CreateDirectory(Path.Combine(_root, "moved")).FullName;
        var config = new EditorConfig();
        config.SharedMediaFolders["stock"] = present;
        config.SharedMediaFolders["music"] = Path.Combine(_root, "gone");
        using var folders = new SharedMediaFolderService(config);
        using Scope scope = await OpenAsync(context => context.Setup(x => x.GetService(typeof(ISharedMediaFolderHost))).Returns(folders));
        scope.Browser.ShowPlaces();
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Browser.SharedFolders.Select(folder => folder.Name.Value), Is.EqualTo(new[] { "stock" }));
            Assert.That(scope.Browser.MissingSharedFolders.Select(folder => (folder.Name, folder.CanDownload)), Is.EqualTo(new[] { ("music", false) }));
        });

        scope.Browser.SetSharedFolderLocation(scope.Browser.MissingSharedFolders.Single(), moved);
        Assert.Multiple(() =>
        {
            Assert.That(scope.Browser.SharedFolders.Select(folder => folder.Name.Value), Is.EquivalentTo(new[] { "music", "stock" }));
            Assert.That(scope.Browser.MissingSharedFolders, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task The_folder_for_materials_has_its_name_in_the_language_of_the_user()
    {
        string materials = Directory.CreateDirectory(BeutlEnvironment.GetMaterialsDirectoryPath()).FullName;
        var config = new EditorConfig();
        config.SharedMediaFolders[Path.GetFileName(materials)] = materials;
        config.SharedMediaFolders["my own name"] = materials;
        config.SharedMediaFolders["root"] = _root;
        using var folders = new SharedMediaFolderService(config);
        using Scope scope = await OpenAsync(context => context.Setup(x => x.GetService(typeof(ISharedMediaFolderHost))).Returns(folders));
        scope.Browser.ShowPlaces();
        Assert.That(
            scope.Browser.SharedFolders.Select(folder => folder.Name.Value), Is.EquivalentTo(new[] { Strings.Materials, "my own name", "root" }));

        scope.Browser.RootPath.Value = materials;
        Assert.Multiple(() =>
        {
            Assert.That(scope.Browser.BreadcrumbItems[^1].Name, Is.EqualTo(Strings.Materials));
            Assert.That(scope.Browser.Header.Value, Is.EqualTo(Strings.Materials));
        });

        scope.Browser.RootPath.Value = Path.GetDirectoryName(materials)!;
        Assert.That(scope.Browser.Items.Single(item => item.FullPath == materials).Name.Value, Is.EqualTo(Strings.Materials));
    }

    [AvaloniaTest]
    public async Task The_source_of_a_shared_folder_is_said_before_it_is_downloaded()
    {
        using var folders = new SharedMediaFolderService(new EditorConfig());
        Project project = await OpenProjectWithFolderAsync("https://user:secret@example.com/logos.git");
        using Scope scope = await OpenAsync(context =>
        {
            context.Setup(x => x.GetService(typeof(Scene))).Returns(project.Items.OfType<Scene>().First());
            context.Setup(x => x.GetService(typeof(ISharedMediaFolderHost))).Returns(folders);
        });
        scope.Browser.ShowPlaces();
        HeadlessTestHelpers.Render(5);

        MissingSharedFolderViewModel folder = scope.Browser.MissingSharedFolders.Single();
        Assert.That(folder.Remote, Is.EqualTo("https://example.com/logos.git"));
        Button button = scope.View.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext == folder && button.IsEffectivelyVisible);
        scope.Click(button);
        FAMenuFlyoutItem source = button.FindAncestorOfType<FilePlacesView>()!.OpenedMenu!.Items.OfType<FAMenuFlyoutItem>().First();
        Assert.That(source.Text, Is.EqualTo(string.Format(MissingMediaStrings.RemoteLabel, "https://example.com/logos.git")));
    }

    [AvaloniaTest]
    public void The_row_of_a_shared_folder_follows_its_download()
    {
        var folder = new MissingSharedFolderViewModel("logos", "https://example.com/logos.git");
        var download = new SharedMediaDownload("logos", _root);
        folder.Show(download);
        Assert.That(folder.IsProgressUnknown.Value, Is.True);

        download.Report("Receiving objects:  42% (42/100)");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(folder.Progress.Value, Is.EqualTo(42));
            Assert.That(folder.IsProgressUnknown.Value, Is.False);
        });

        download.Cancel();
        HeadlessTestHelpers.Settle();
        Assert.That(folder.Status.Value, Is.EqualTo(SettingsStrings.SharedMediaFolder_DownloadCanceling));

        folder.Show(null);
        download.Report("Receiving objects:  90% (90/100)");
        HeadlessTestHelpers.Settle();
        Assert.That(folder.Status.Value, Is.EqualTo(SettingsStrings.SharedMediaFolder_NotOnThisComputer));
    }

    // A project that was made on another computer, which has a shared folder that this one does not know.
    private static async Task<Project> OpenProjectWithFolderAsync(string remote)
    {
        Project project = (await TestShell.OpenNewSceneAsync("files-remote")).Project;
        typeof(Project).GetProperty(nameof(Project.ListedSharedMediaFolders), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(project, new Dictionary<string, string?> { ["logos"] = remote });
        return project;
    }

    [AvaloniaTest]
    public async Task The_media_stay_listed_while_another_page_is_shown()
    {
        Image("a.png");
        using Scope scope = await OpenAsync();
        FileSystemItemViewModel listed = scope.Browser.MediaFileItems.Single();
        scope.Browser.ShowPlaces();
        Image("b.png");
        scope.Browser.ShowProject(null);
        Assert.That(scope.Browser.MediaFileItems, Does.Contain(listed));

        // What changed in the meantime is found all the same.
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Browser.MediaFileItems.Count == 2);
        Assert.That(scope.Browser.MediaFileItems, Does.Contain(listed));
    }

    [AvaloniaTest]
    public void A_status_is_left_out_where_it_does_not_fit_beside_the_name()
    {
        var status = new TextBlock { Text = "not here" };
        var panel = new NameAndStatusPanel { Children = { new TextBlock { Text = "Channel logos" }, status } };
        panel.Measure(Avalonia.Size.Infinity);
        double needed = panel.DesiredSize.Width;
        foreach ((double width, bool fits) in new[] { (needed, true), (needed - 1, false) })
        {
            panel.Measure(new Avalonia.Size(width, 20));
            panel.Arrange(new Avalonia.Rect(0, 0, width, 20));
            Assert.That(status.Bounds.Width, fits ? Is.GreaterThan(0) : Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task The_page_and_its_order_come_back_with_the_layout()
    {
        using Scope scope = await OpenAsync();
        scope.Browser.ShowPlaces();
        scope.Browser.ProjectSort.Value = FileBrowserSort.Size;
        scope.Browser.FolderSort.Value = FileBrowserSort.Added;
        var json = new JsonObject();
        scope.Browser.WriteToJson(json);

        using var restored = new FileBrowserTabViewModel(CreateContext().Object);
        restored.ReadFromJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Page.Value, Is.EqualTo(FileBrowserPage.Places));
            Assert.That(restored.ProjectSort.Value, Is.EqualTo(FileBrowserSort.Size));
            Assert.That(restored.FolderSort.Value, Is.EqualTo(FileBrowserSort.Added));
        });

        // A layout of an earlier version, and one of a later version with an order that this one does not know.
        restored.ReadFromJson(new JsonObject { ["IsHomeView"] = true, ["IsMediaFilesIconView"] = false, ["ProjectSort"] = 99 });
        Assert.That(restored.ProjectSort.Value, Is.EqualTo(FileBrowserSort.Size));
    }

    private static void RaiseClick(FAMenuFlyoutItem item)
        => item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));

    private static DragEventArgs CreateDrop(Control target, params string[] paths)
    {
        var data = new DataTransfer();
        foreach (string path in paths) data.Add(DataTransferItem.CreateFile(Directory.Exists(path) ? Folder(path) : StorageFile(path)));
        return new DragEventArgs(DragDrop.DropEvent, data, target, default, KeyModifiers.None) { DragEffects = DragDropEffects.Copy };
    }

    private static IStorageFolder Folder(string path)
        => Mock.Of<IStorageFolder>(folder => folder.Path == new Uri(path) && folder.Name == Path.GetFileName(path));

    private static IStorageFile StorageFile(string path)
        => Mock.Of<IStorageFile>(file => file.Path == new Uri(path) && file.Name == Path.GetFileName(path));

    private string Write(params string[] path)
    {
        string file = Path.Combine([_root, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, path[^1]);
        return file;
    }

    private string Image(params string[] path)
    {
        string file = Write(path);
        WriteImage(file);
        return file;
    }

    private static void WriteImage(string path)
    {
        using var bitmap = new SKBitmap(32, 18);
        bitmap.Erase(SKColors.SeaGreen);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private Mock<IEditorContext> CreateContext()
    {
        Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
        context.Setup(x => x.GetService(typeof(Scene))).Returns(new Scene { Uri = new Uri(Path.Combine(_root, "main.scene")) });
        return context;
    }

    private Scope? _scope;

    private async Task<Scope> OpenAsync(
        Action<Mock<IEditorContext>>? setUp = null, int width = 400, bool folder = false, IStorageProvider? storage = null,
        string? editor = null)
    {
        Mock<IEditorContext> context = CreateContext();
        setUp?.Invoke(context);
        // Only a real editor lets files be written.
        var browser = new FileBrowserTabViewModel(
            editor != null ? (await TestShell.OpenNewSceneAsync(editor)).Editor : context.Object);
        if (folder) browser.RootPath.Value = _root;
        _scope = new Scope(browser, width, storage);
        await HeadlessTestHelpers.WaitUntilAsync(() => !browser.IsLoadingMediaFiles.Value);
        HeadlessTestHelpers.Render(5);
        return _scope;
    }

    private sealed class Scope : IDisposable
    {
        public Scope(FileBrowserTabViewModel browser, int width, IStorageProvider? storage = null)
        {
            Browser = browser;
            View = new FileBrowserTabView { DataContext = browser };
            Window = new Window { Content = View, Width = width, Height = 500 };
            ToolTip.SetServiceEnabled(Window, false);
            if (storage != null)
                TestStorageProviderFactory.SetProvider(Window, storage);
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public FileBrowserTabViewModel Browser { get; }

        public FileBrowserTabView View { get; }

        public Window Window { get; }

        public string?[] Titles => [.. Browser.Groups.Value.Select(group => group.Title)];

        public string[] Listed => [.. Browser.Groups.Value.SelectMany(group => group.Items).Select(item => item.FileName)];

        public string? EmptyTitle => View.GetVisualDescendants().OfType<EmptyState>().SingleOrDefault(state => state.IsEffectivelyVisible)?.Title;

        public void Hover(Control control)
        {
            Window.MouseMove(Center(control));
            HeadlessTestHelpers.Render(3);
        }

        public void Click(Control control, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Point point = Center(control);
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left, modifiers);
            Window.MouseUp(point, MouseButton.Left, modifiers);
            HeadlessTestHelpers.Render(3);
        }

        public void DoubleClick(Control control, Action? afterFirst = null)
            => HeadlessTestHelpers.DoubleClick(Window, Center(control), ticks: 3, afterFirst: afterFirst);

        // Starts to drag the control, and does something while the drag goes on.
        public async Task WhileDraggingAsync(Control control, TaskCompletionSource<IStorageFolder?> data, Action action)
        {
            Point start = Center(control);
            Window.MouseMove(start);
            Window.MouseDown(start, MouseButton.Left);
            Window.MouseMove(start + new Point(8, 0), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.That(FileItemDragBehavior.IsInternalDragInProgress, Is.True);
            action();
            HeadlessTestHelpers.Settle();
            data.SetResult(null);
            Window.MouseUp(start, MouseButton.Left);
            await HeadlessTestHelpers.WaitUntilAsync(() => !FileItemDragBehavior.IsInternalDragInProgress);
        }

        public void Press(Key key, Control control, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            control.Focus(NavigationMethod.Tab);
            Window.KeyPress(key, modifiers, PhysicalKey.None, null);
            Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
            HeadlessTestHelpers.Render(3);
        }

        private Point Center(Control control)
            => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;

        public void Dispose()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            Browser.Dispose();
        }
    }
}
