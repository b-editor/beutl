using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// What the file tab says about the files that the project uses.
[TestFixture, NonParallelizable]
public sealed class FileBrowserUseTests
{
    private string _outside = null!;

    [SetUp]
    public void SetUp() => _outside = Directory.CreateTempSubdirectory("beutl-use-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_outside, recursive: true);

    [AvaloniaTest]
    public async Task Used_files_have_a_mark_and_can_be_left_out()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("use-marks")).Editor;
        string used = Image(TestShell.ProjectRoot(editor), "used.png");
        string unused = Image(TestShell.ProjectRoot(editor), "unused.png");
        await AddAsync(editor, used);
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(used, true);
        Assert.Multiple(() =>
        {
            Assert.That(tab.Listed, Is.EquivalentTo(new[] { used, unused }));
            Assert.That(tab.Marked, Is.EqualTo(new[] { used }));
        });

        tab.Browser.ShowsUnusedOnly.Value = true;
        HeadlessTestHelpers.Render(3);
        Assert.That(tab.Listed, Is.EqualTo(new[] { unused }));

        // An edit changes the marks, and what is left out with them.
        await AddAsync(editor, unused, layer: 1);
        await tab.WaitForUseAsync(unused, true);
        // What the edit writes into the project folder starts another search, and the empty state is hidden until it ends.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => tab.EmptyTitle == Strings.FileBrowser_NoUnusedMedia,
            message: $"The empty state was expected to say \"{Strings.FileBrowser_NoUnusedMedia}\".");
        editor.HistoryManager.Undo();
        await tab.WaitForUseAsync(unused, false);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => tab.Listed.SequenceEqual([unused]),
            message: "Only the file that is no longer used was expected to be listed.");
    }

    [AvaloniaTest]
    public async Task Used_files_from_elsewhere_are_listed_also_when_they_are_gone()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("use-outside")).Editor;
        string outside = Image(_outside, "outside.png");
        await AddAsync(editor, outside);
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(outside, true);
        Assert.Multiple(() =>
        {
            Assert.That(tab.Browser.Page.Value, Is.EqualTo(FileBrowserPage.Project), "A project that uses media has some.");
            Assert.That(tab.Listed, Is.EqualTo(new[] { outside }));
            Assert.That(tab.Browser.CanAdd(tab.Item(outside)), Is.True);
        });

        File.Delete(outside);
        tab.Browser.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.OtherUsedItems.SingleOrDefault()?.IsMissing.Value == true);
        HeadlessTestHelpers.Render(3);
        FileSystemItemViewModel item = tab.Item(outside);
        FAMenuFlyout menu = tab.View.CreateFileMenu(tab.Browser, item, tab.View.FindEntry(item));
        Assert.Multiple(() =>
        {
            Assert.That(tab.Listed, Is.EqualTo(new[] { outside }));
            Assert.That(tab.Browser.CanAdd(item), Is.False);
            Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Select(entry => entry.Tag), Is.EqualTo(new[] { "Relink", "ShowOnTimeline" }));
        });
    }

    [AvaloniaTest]
    public async Task A_file_that_a_closed_scene_uses_is_used()
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("use-closed");
        string root = TestShell.ProjectRoot(editor);
        string image = Image(root, "closed.png");
        using var tab = new Tab(editor);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Listed.Length == 1);
        Assert.That(tab.Browser.IsUsed(tab.Item(image)), Is.False);

        var closed = new Scene(320, 240, "Closed") { Uri = new Uri(Path.Combine(root, "closed", "closed.scene")) };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = new Uri(Path.Combine(root, "closed", "a.belm")) };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(image) } });
        closed.Children.Add(element);
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(closed);
        await tab.WaitForUseAsync(image, true);

        // An edit of the open scene does not look at the closed one again.
        var use = (ProjectMediaUse)editor.GetRequiredService<IProjectMediaUse>();
        int scanned = use.ScannedScenes;
        await AddAsync(editor, Image(root, "open.png"));
        editor.Scene.Children.Single().Start.Value = MediaTime.FromSeconds(1);
        use.GetUses();
        Assert.That(use.ScannedScenes, Is.EqualTo(scanned));

        closed.Children.Remove(element);
        await tab.WaitForUseAsync(image, false);
    }

    [AvaloniaTest]
    public async Task What_a_scene_uses_can_be_asked_for_while_it_is_added()
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("use-added");
        string image = Image(_outside, "added.png");
        var added = new Scene(320, 240, "Added") { Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "added", "added.scene")) };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "added", "a.belm")) };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(image) } });
        added.Children.Add(element);
        // Heard of before the service is, which begins to follow the project when it is asked for.
        ProjectMediaUse? use = null;
        IReadOnlyList<MediaUse> uses = [];
        project.Items.CollectionChanged += (_, _) => uses = use!.GetUses();
        use = new ProjectMediaUse(editor.Workspace);
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(added);
        Assert.That(uses, Is.EqualTo(new[] { new MediaUse(image, added, element) }));
    }

    [AvaloniaTest]
    public async Task A_file_that_is_gone_from_another_scene_leads_to_that_scene()
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("use-gone-elsewhere");
        string root = TestShell.ProjectRoot(editor);
        string gone = Path.Combine(_outside, "gone.png");
        var other = new Scene(320, 240, "Other") { Uri = new Uri(Path.Combine(root, "other", "other.scene")) };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = new Uri(Path.Combine(root, "other", "a.belm")) };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(gone) } });
        other.Children.Add(element);
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(other);
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(gone, true);

        await tab.Browser.RelinkAsync(tab.Item(gone));
        await HeadlessTestHelpers.WaitUntilAsync(() => (TestShell.Editor.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene == other);
    }

    [AvaloniaTest]
    public async Task A_file_that_is_used_through_a_link_can_be_shown_too()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("use-link")).Editor;
        string image = Image(TestShell.ProjectRoot(editor), "real.png");
        string link = Path.Combine(_outside, "link.png");
        try
        {
            File.CreateSymbolicLink(link, image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore("This system does not let the test make links.");
        }

        await AddAsync(editor, link);
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(image, true);
        tab.Browser.ShowUsers(tab.Browser.MediaFileItems.Single(item => item.FullPath == image));
        HeadlessTestHelpers.Settle();
        Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedElements, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task The_elements_that_use_a_file_are_selected()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("use-show")).Editor;
        string image = Image(TestShell.ProjectRoot(editor), "shown.png");
        await AddAsync(editor, image);
        await AddAsync(editor, image, layer: 1);
        await AddAsync(editor, Image(TestShell.ProjectRoot(editor), "other.png"), layer: 2);
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(image, true);

        tab.Browser.ShowUsers(tab.Item(image));
        HeadlessTestHelpers.Settle();
        Assert.That(
            editor.GetRequiredService<IEditorSelection>().SelectedElements.Select(element => element.ZIndex.Value), Is.EquivalentTo(new[] { 0, 1 }));
    }

    [AvaloniaTest]
    public async Task The_selected_element_gets_another_file_in_one_step()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("use-replace");
        string first = Image(TestShell.ProjectRoot(editor), "first.png");
        string second = Image(TestShell.ProjectRoot(editor), "second.png");
        await AddAsync(editor, first);
        Element element = scene.Children.Single();
        using var tab = new Tab(editor);
        await tab.WaitForUseAsync(first, true);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(null);
        Assert.That(tab.Browser.CanReplaceSelected(tab.Item(second)), Is.False, "Nothing is selected.");

        selection.Select(element);
        Assert.That(tab.Browser.CanReplaceSelected(tab.Item(second)), Is.True);
        MediaTime length = element.Length.Value;
        await tab.Browser.ReplaceSelectedAsync(tab.Item(second));
        SourceImage image = element.Objects.OfType<SourceImage>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(second));
            Assert.That(element.Length.Value, Is.EqualTo(length));
        });
        editor.HistoryManager.Undo();
        Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(first));

        element.IsLocked.Value = true;
        Assert.That(tab.Browser.CanReplaceSelected(tab.Item(second)), Is.False, "The element is locked.");
    }

    [AvaloniaTest]
    public async Task A_proxy_is_offered_for_a_video_without_one()
    {
        string video = Path.Combine(_outside, "clip.mp4");
        await File.WriteAllBytesAsync(video, new byte[64]);
        string image = Image(_outside, "still.png");
        var queue = new Mock<IProxyJobQueue>();
        var store = new Mock<IProxyStore>();
        queue.Setup(x => x.Pending()).Returns([]);
        store.Setup(x => x.Enumerate()).Returns([]);
        Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
        context.Setup(x => x.GetService(typeof(IProxyJobQueue))).Returns(queue.Object);
        context.Setup(x => x.GetService(typeof(IProxyStore))).Returns(store.Object);
        using var browser = new FileBrowserTabViewModel(context.Object);
        browser.RootPath.Value = _outside;
        FileSystemItemViewModel clip = browser.Items.Single(item => item.FullPath == video);
        FileSystemItemViewModel still = browser.Items.Single(item => item.FullPath == image);
        Assert.Multiple(() =>
        {
            Assert.That(browser.CanGenerateProxy(clip), Is.True);
            Assert.That(browser.CanGenerateProxy(still), Is.False);
        });

        await browser.GenerateProxiesAsync([clip, still]);
        queue.Verify(
            x => x.EnqueueAsync(It.Is<ProxyFingerprint>(source => source.AbsolutePath == ProxyFingerprint.ResolveComparableKey(video)), It.IsAny<ProxyPreset>(), 1, default, default), Times.Once);
        Assert.That(queue.Invocations.Count(call => call.Method.Name == nameof(IProxyJobQueue.EnqueueAsync)), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Another_scene_of_the_project_can_be_put_at_the_playhead()
    {
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("use-scenes");
        string root = TestShell.ProjectRoot(editor);
        var opening = new Scene(320, 240, "Opening") { Uri = new Uri(Path.Combine(root, "opening", "opening.scene")), Duration = { Value = MediaTime.FromSeconds(10) } };
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(opening);
        using var tab = new Tab(editor);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.Groups.Value.Any(group => group.Title == Strings.Scene));
        HeadlessTestHelpers.Render(3);

        FileSystemItemViewModel item = tab.Browser.SceneItems.Single();
        FAMenuFlyout menu = tab.View.CreateFileMenu(tab.Browser, item, tab.View.FindEntry(item));
        Assert.Multiple(() =>
        {
            Assert.That(item.Title, Is.EqualTo("Opening"));
            Assert.That(item.DurationText.Value, Is.EqualTo("0:10"));
            Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Select(entry => entry.Tag), Is.EqualTo(new[] { "Add", "OpenScene" }));
        });

        // A drag takes all that is selected, also when it starts at the scene.
        string image = Image(root, "dragged.png");
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.MediaFileItems.Any(file => file.FullPath == image));
        FileSystemItemViewModel dragged = tab.Item(image);
        tab.Browser.SelectedItems.Add(dragged);
        tab.Browser.SelectedItems.Add(item);
        Assert.That(FileItemDragBehavior.GetDraggedItems(tab.Browser, item), Is.EqualTo(new[] { dragged, item }));

        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
        await tab.Browser.AddAsync([item], tab.View, new Beutl.Editor.Components.Helpers.CaptionTemplateChooser());
        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedElements, Is.EqualTo(new[] { element }));
            Assert.That(
                ((ReferenceExpression<Scene?>)element.Objects.OfType<SceneDrawable>().Single().ReferencedScene.Expression!).ObjectId, Is.EqualTo(opening.Id.Value));
        });
    }

    private static async Task AddAsync(EditViewModel editor, string image, int layer = 0)
        => Assert.That((await TestShell.AddElementAsync(
            editor, () => new SourceImage { Source = { Value = ImageSource.Open(image) } }, MediaTime.Zero, MediaTime.FromSeconds(1), layer)).IsSuccess, Is.True);

    private static string Image(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        using var bitmap = new SKBitmap(32, 18);
        bitmap.Erase(SKColors.SeaGreen);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private sealed class Tab : IDisposable
    {
        private readonly Window _window;

        public Tab(EditViewModel editor)
        {
            Browser = new FileBrowserTabViewModel(editor);
            View = new FileBrowserTabView { DataContext = Browser };
            _window = new Window { Content = View, Width = 400, Height = 500 };
            _window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public FileBrowserTabViewModel Browser { get; }

        public FileBrowserTabView View { get; }

        private IEnumerable<FileSystemItemViewModel> Items => Browser.Groups.Value.SelectMany(group => group.Items);

        public string[] Listed => [.. Items.Select(item => item.FullPath)];

        public string[] Marked => [.. View.GetVisualDescendants().OfType<Border>()
            .Where(mark => mark.Name == "PART_Used" && mark.IsEffectivelyVisible).Select(mark => ((FileSystemItemViewModel)mark.DataContext!).FullPath)];

        public string? EmptyTitle => View.GetVisualDescendants().OfType<EmptyState>().SingleOrDefault(state => state.IsEffectivelyVisible)?.Title;

        public FileSystemItemViewModel Item(string path)
            => Browser.MediaFileItems.Concat(Browser.OtherUsedItems).Single(item => item.FullPath == path);

        public async Task WaitForUseAsync(string path, bool isUsed)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => Browser.MediaFileItems.Concat(Browser.OtherUsedItems).Any(item => item.FullPath == path && Browser.IsUsed(item) == isUsed));
            HeadlessTestHelpers.Render(3);
        }

        public void Dispose()
        {
            _window.Close();
            HeadlessTestHelpers.Settle();
            Browser.Dispose();
        }
    }
}
