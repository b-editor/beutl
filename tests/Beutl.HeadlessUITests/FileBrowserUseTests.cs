using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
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
        Assert.That(tab.EmptyTitle, Is.EqualTo(Strings.FileBrowser_NoUnusedMedia));
        editor.HistoryManager.Undo();
        await tab.WaitForUseAsync(unused, false);
        Assert.That(tab.Listed, Is.EqualTo(new[] { unused }));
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

        closed.Children.Remove(element);
        await tab.WaitForUseAsync(image, false);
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
