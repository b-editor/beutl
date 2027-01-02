using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Components;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class NodeTemplatesInFilesTests
{
    private readonly string _name = $"Time kit {Guid.NewGuid():N}"[..16];
    private GroupNodeTemplate _template = null!;

    private static string Folder => GroupNodeTemplates.Default.Directory;

    [SetUp]
    public void SetUp()
    {
        var group = new GroupNode();
        group.Group.Value.Nodes.Add(new TimeNode());
        _template = GroupNodeTemplates.Default.Save(group, _name)!;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (GroupNodeTemplate template in GroupNodeTemplates.Default.List().Where(template => template.Name.StartsWith(_name, StringComparison.Ordinal)))
            File.Delete(template.FilePath);
    }

    [AvaloniaTest]
    public async Task A_node_template_is_renamed_and_deleted_below_the_templates()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-template-files");
        using var browser = new FileBrowserTabViewModel(editor);
        var view = new FileBrowserTabView { DataContext = browser };
        var window = new Window { Content = view, Width = 420, Height = 500, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        try
        {
            string templates = BeutlEnvironment.GetTemplatesDirectoryPath();
            browser.RootPath.Value = templates;
            await HeadlessTestHelpers.WaitUntilAsync(() => Listed(Folder));

            // The first one is saved while the templates show.
            Directory.Move(Folder, Folder + ".away");
            browser.Refresh();
            Assert.That(Listed(Folder), Is.False);
            GroupNodeTemplates.Default.Save(new GroupNode(), _name + " first");
            Assert.That(Listed(Folder), Is.True);
            Directory.Delete(Folder, recursive: true);
            Directory.Move(Folder + ".away", Folder);

            HeadlessCapture.SaveIfRequested(window, nameof(NodeTemplatesInFilesTests), "templates");
            FileSystemItemViewModel folder = browser.Items.Single(item => item.FullPath == Folder);
            FAMenuFlyout menu = view.CreateFileMenu(browser, folder, Entry(Folder));
            Assert.Multiple(() =>
            {
                Assert.That(folder.Name.Value, Is.EqualTo(Strings.NodeGraph));
                Assert.That(folder.CanDrag, Is.False, "it has to stay where settings sync looks for it");
                Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Tag), Has.None.AnyOf("Rename", "Delete"));
            });

            browser.SearchText.Value = _name;
            await HeadlessTestHelpers.WaitUntilAsync(() => Listed(_template.FilePath));
            browser.SearchText.Value = string.Empty;

            browser.OpenItem(folder);
            await HeadlessTestHelpers.WaitUntilAsync(() => Listed(_template.FilePath));
            HeadlessCapture.SaveIfRequested(window, nameof(NodeTemplatesInFilesTests), "nodes");
            menu = view.CreateFileMenu(browser, Item(_template.FilePath), Entry(_template.FilePath));
            Assert.Multiple(() =>
            {
                Assert.That(browser.BreadcrumbItems.TakeLast(2).Select(item => item.Name), Is.EqualTo(new[] { Strings.Templates, Strings.NodeGraph }));
                Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Tag), Does.Contain("Rename").And.Contain("Delete").And.Not.Contain("Add"));
            });

            await browser.RenameItemAsync(Item(_template.FilePath), _name + " 2");
            string renamed = Path.Combine(Folder, _name + " 2.json");
            await HeadlessTestHelpers.WaitUntilAsync(() => Listed(renamed));
            Assert.That(Names(), Is.EqualTo(new[] { _name + " 2" }));

            browser.MoveToTrashAsync = path =>
            {
                File.Delete(path);
                return Task.FromResult(FileTrashResult.Moved);
            };
            await browser.DeleteItemAsync(Item(renamed));
            await HeadlessTestHelpers.WaitUntilAsync(() => !Listed(renamed));
            Assert.That(Names(), Is.Empty);

            browser.NavigateUp();
            Assert.That(browser.RootPath.Value, Is.EqualTo(templates));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        FileSystemItemViewModel Item(string path) => browser.Items.Single(item => item.FullPath == path);

        FileEntryControl? Find(string path)
            => view.GetVisualDescendants().OfType<FileEntryControl>().FirstOrDefault(entry => entry.IsEffectivelyVisible && entry.Item?.FullPath == path);

        FileEntryControl Entry(string path) => Find(path)!;

        bool Listed(string path)
        {
            HeadlessTestHelpers.Render();
            return Find(path) is not null;
        }

        string[] Names() => [.. GroupNodeTemplates.Default.List().Select(template => template.Name).Where(name => name.StartsWith(_name, StringComparison.Ordinal))];
    }

    [AvaloniaTest]
    public async Task A_dragged_node_template_goes_on_a_node_graph_and_nowhere_else()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-template-drop");
        var graph = new GraphModel();
        await TestShell.AddElementAsync(editor, () => new NodeGraphDrawable { Model = { Value = graph } }, MediaTime.Zero, MediaTime.FromSeconds(2));
        using var model = new NodeGraphViewModel(graph, editor);
        var view = new NodeGraphView { DataContext = model };
        var window = new Window { Content = view, Width = 800, Height = 550 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            using var thumbnails = new FileThumbnailService(TestShell.Decoders, TestShell.Templates);
            using var item = new FileSystemItemViewModel(thumbnails, _template.FilePath, isDirectory: false);
            using DataTransfer data = await FileItemDragBehavior.CreateDragDataAsync(window.StorageProvider, [item, item]);
            Assert.That(data.Formats, Is.All.EqualTo(BeutlDataFormats.GroupNodeTemplate), "the timeline takes files");

            var enter = new DragEventArgs(DragDrop.DragEnterEvent, data, view, new Point(300, 200), KeyModifiers.None);
            view.RaiseEvent(enter);
            Assert.That(enter.DragEffects, Is.EqualTo(DragDropEffects.Copy));
            view.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, view, new Point(300, 200), KeyModifiers.None));
            HeadlessTestHelpers.Render(2);

            GroupNode[] added = [.. graph.Nodes.OfType<GroupNode>()];
            Assert.That(added.Select(node => node.Group.Value.Nodes.Single()), Is.All.TypeOf<TimeNode>());
            Assert.That(added[0].Position.Value.X, Is.LessThan(300).And.GreaterThan(0), "its top edge is under the pointer");
            Assert.That(added.Select(node => node.Position.Value.Y - added[0].Position.Value.Y), Is.EqualTo(new[] { 0d, 24d }));
            editor.HistoryManager.Undo();
            Assert.That(graph.Nodes, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
