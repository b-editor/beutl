using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using RectShape = Beutl.Graphics.Shapes.RectShape;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// A package's materials and templates are installed into a directory named after the package ID. The editor
// shows the package's title for that directory, and offers its templates in a submenu of their own.
[TestFixture, NonParallelizable]
public sealed class PackageDataDisplayTests
{
    private const string Title = "Neon Titles";

    private readonly List<string> _paths = [];
    private string _id = null!;

    private static string TemplatesRoot => BeutlEnvironment.GetTemplatesDirectoryPath();

    [SetUp]
    public void SetUp()
    {
        // A title is remembered per package version, so each test installs a package of its own.
        _id = $"Beutl.Package.DisplayTest.{Guid.NewGuid():N}";
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string path in _paths)
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }

        _paths.Clear();
        TestShell.Templates.RefreshFromFileSystem();
    }

    [AvaloniaTest]
    public async Task Add_from_template_offers_a_submenu_per_directory_and_names_a_package_by_its_title()
    {
        string package = InstallTemplatePackage();
        WriteTemplate(Path.Combine(package, "Titles", "Neon intro.json"));
        WriteTemplate(Path.Combine(package, "Titles", "Neon outro.json"));
        WriteTemplate(Path.Combine(package, "Lower thirds", "Name tag.json"));
        const string own = "My title";
        WriteTemplate(Path.Combine(TemplatesRoot, own + ".json"));
        TestShell.Templates.RefreshFromFileSystem();

        // Wide enough for the three submenus to open to the right, as they do on a desktop.
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "package-template-menu", MediaTime.FromSeconds(10), width: 1280, theme: ThemeVariant.Dark);
        host.Window.Height = 620;
        HeadlessTestHelpers.Render(5);
        var menu = (FAMenuFlyout)host.Timeline.ContextFlyout!;
        HeadlessTestHelpers.Click(host.Timeline, new Point(40, 100), MouseButton.Right, move: true, ticks: 5);
        Assert.That(menu.IsOpen, Is.True);

        FAMenuFlyoutSubItem add = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.AddFromTemplate);
        FAMenuFlyoutSubItem pack = add.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Title);
        Assert.Multiple(() =>
        {
            Assert.That(add.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.Text), Does.Not.Contain(_id));
            // The user's own template stays one click away, after the submenus.
            Assert.That(add.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text), Does.Contain(own));
            Assert.That(add.Items.Cast<object>().SkipWhile(item => item is FAMenuFlyoutSubItem), Has.All.InstanceOf<FAMenuFlyoutItem>());
            Assert.That(pack.Items.Cast<object>().Select(item => ((FAMenuFlyoutSubItem)item).Text),
                Is.EqualTo(new[] { "Lower thirds", "Titles" }));
        });
        FAMenuFlyoutSubItem titles = pack.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == "Titles");
        Assert.That(titles.Items.Cast<object>().Select(item => ((FAMenuFlyoutItem)item).Text),
            Is.EquivalentTo(new[] { "Neon intro", "Neon outro" }));

        OpenSubmenu(add);
        OpenSubmenu(pack);
        OpenSubmenu(titles);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(PackageDataDisplayTests), "add-from-template");

        FAMenuFlyoutItem intro = titles.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == "Neon intro");
        Assert.That(host.Scene.Children, Is.Empty);
        HeadlessTestHelpers.Click(intro, move: true);
        HeadlessTestHelpers.Settle();

        Assert.That(host.Scene.Children, Has.Count.EqualTo(1));
    }

    // A package on its own has nothing to be told apart from, so its templates are listed without a submenu.
    [AvaloniaTest]
    public void Templates_that_share_one_directory_are_listed_without_a_submenu()
    {
        string package = InstallTemplatePackage();
        string intro = Path.Combine(package, "Neon intro.json");
        string outro = Path.Combine(package, "Neon outro.json");
        WriteTemplate(intro);
        WriteTemplate(outro);
        TestShell.Templates.RefreshFromFileSystem();
        ObjectTemplateItem[] templates =
            [TestShell.Templates.TryLoadFromFile(intro)!, TestShell.Templates.TryLoadFromFile(outro)!];

        ObjectTemplateFolder menu = ObjectTemplateFolder.Create(TestShell.Templates, templates).SkipSingleFolders();

        Assert.Multiple(() =>
        {
            Assert.That(menu.Name, Is.EqualTo(Title));
            Assert.That(menu.Folders, Is.Empty);
            Assert.That(menu.Templates.Select(template => template.Name.Value), Is.EqualTo(new[] { "Neon intro", "Neon outro" }));
        });
    }

    [AvaloniaTest]
    public void File_tab_shows_a_package_directory_by_the_package_title()
    {
        string package = InstallTemplatePackage();
        WriteTemplate(Path.Combine(package, "Neon intro.json"));
        // By ID the package sorts before this folder; by the title it shows, after it.
        string folder = Path.Combine(TemplatesRoot, "Clips " + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        _paths.Add(folder);

        var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object);
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window { Content = view, Width = 460, Height = 320, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            vm.ViewMode.Value = FileBrowserViewMode.List;
            vm.RootPath.Value = TemplatesRoot;
            window.Show();
            HeadlessTestHelpers.Render(5);

            FileSystemItemViewModel item = vm.Items.Single(x => x.FullPath == package);
            Assert.Multiple(() =>
            {
                Assert.That(item.Name.Value, Is.EqualTo(Title));
                Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text), Does.Contain(Title));
                Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text), Does.Not.Contain(_id));
                Assert.That(
                    vm.Items.Where(x => x.FullPath == package || x.FullPath == folder).Select(x => x.FullPath),
                    Is.EqualTo(new[] { folder, package }));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(PackageDataDisplayTests), "file-tab-list");

            // Renaming works on the directory, so it starts from the name on disk.
            Border border = view.GetVisualDescendants().OfType<Border>()
                .Single(x => x.Classes.Contains("file-item") && ReferenceEquals(x.DataContext, item));
            Point point = border.TranslatePoint(new Point(8, border.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            var menu = (FAMenuFlyout)border.ContextFlyout!;
            Assert.That(menu.IsOpen, Is.True);
            menu.Items.OfType<FAMenuFlyoutItem>().Single(x => x.Text == Strings.RenameMenu)
                .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(5);
            Assert.That(window.GetVisualDescendants().OfType<TextBox>().Select(box => box.Text), Does.Contain(_id));
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            HeadlessTestHelpers.Render(3);

            vm.OpenItem(item);
            HeadlessTestHelpers.Render(5);

            Assert.Multiple(() =>
            {
                Assert.That(vm.RootPath.Value, Is.EqualTo(package));
                Assert.That(vm.BreadcrumbItems[^1].Name, Is.EqualTo(Title));
                Assert.That(vm.BreadcrumbItems[^1].FullPath, Is.EqualTo(package));
                Assert.That(vm.Header.Value, Is.EqualTo(Title));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(PackageDataDisplayTests), "file-tab-opened");
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    // The property editors fill "Apply template" the same way as the timeline fills "Add from template".
    [AvaloniaTest]
    public async Task A_property_editor_offers_templates_in_a_submenu_per_directory()
    {
        await TestReset.ResetShellAsync();
        string package = InstallTemplatePackage();
        WriteTemplate(Path.Combine(package, "Neon red.json"), new SolidColorBrush(Colors.Red));
        const string own = "My blue";
        WriteTemplate(Path.Combine(TemplatesRoot, own + ".json"), new SolidColorBrush(Colors.Blue));
        TestShell.Templates.RefreshFromFileSystem();

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"package-template-property-{Guid.NewGuid():N}");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync([new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(2), 0,
            new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None);
        Element element = editor.Scene.Children.First();
        var rect = (RectShape)element.Objects[0];
        using var model = new ElementPropertyTabViewModel(editor);
        model.Element.Value = element;
        model.Items[0].IsExpanded.Value = true;
        var view = new ElementPropertyTabView { DataContext = model };
        var window = new Window { Content = view, Width = 480, Height = 900, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            // The shape's fill, the first brush among its properties.
            BrushEditor fill = view.GetVisualDescendants().OfType<BrushEditor>().First();
            Button button = fill.FindControl<Button>("ExpandMenuButton")!;
            var menu = (FAMenuFlyout)button.ContextFlyout!;
            menu.ShowAt(button);
            HeadlessTestHelpers.Settle();
            Assert.That(menu.IsOpen, Is.True);

            FAMenuFlyoutSubItem apply = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.ApplyTemplate);
            FAMenuFlyoutSubItem pack = apply.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Title);
            Assert.Multiple(() =>
            {
                Assert.That(apply.IsVisible && apply.IsEnabled, Is.True);
                Assert.That(pack.Items.Cast<object>().Select(item => ((FAMenuFlyoutItem)item).Text), Is.EqualTo(new[] { "Neon red" }));
                Assert.That(apply.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text), Does.Contain(own));
            });

            pack.Items.OfType<FAMenuFlyoutItem>().Single().RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Settle();

            Assert.That((rect.Fill.Value as SolidColorBrush)?.Color.Value, Is.EqualTo(Colors.Red));
        }
        finally
        {
            window.Close();
        }
    }

    // An update swaps the directory under the same name: the row stays, and takes the new title and its place.
    [AvaloniaTest]
    public async Task An_open_file_tab_takes_the_title_of_an_updated_package()
    {
        string package = InstallTemplatePackage();
        // "Neon Titles" sorts before this folder; the updated title sorts after it.
        string folder = Path.Combine(TemplatesRoot, "Pack " + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        _paths.Add(folder);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Native events stay off, so that only the notification below reaches the tab.
        using var watcher = new DirectoryWatcherService(
            TimeSpan.Zero, action => Dispatcher.UIThread.Post(action), _ => started.TrySetResult());
        using var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, watcher);
        vm.ViewMode.Value = FileBrowserViewMode.List;
        vm.RootPath.Value = TemplatesRoot;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        FileSystemItemViewModel item = vm.Items.Single(x => x.FullPath == package);
        Assert.That(ShownOrder(), Is.EqualTo(new[] { Title, Path.GetFileName(folder) }));

        InstallTemplatePackage("2.0.0", "Zebra Titles");
        watcher.NotifyPathChanged(package);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Items.Single(x => x.FullPath == package), Is.SameAs(item));
            Assert.That(ShownOrder(), Is.EqualTo(new[] { Path.GetFileName(folder), "Zebra Titles" }));
        });

        string[] ShownOrder()
            => vm.Items.Where(x => x.FullPath == package || x.FullPath == folder).Select(x => x.Name.Value).ToArray();
    }

    // The header and the breadcrumb name the directory the way its row does, so they follow an update too.
    [AvaloniaTest]
    public async Task An_open_package_directory_takes_the_new_title_in_its_header_and_breadcrumb()
    {
        string package = InstallTemplatePackage();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new DirectoryWatcherService(
            TimeSpan.Zero, action => Dispatcher.UIThread.Post(action), _ => started.TrySetResult());
        using var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, watcher);
        vm.RootPath.Value = package;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(ShownTitles(), Is.EqualTo((Title, Title)));

        InstallTemplatePackage("2.0.0", "Zebra Titles");
        watcher.NotifyPathChanged(Path.Combine(package, ".beutl-package-owner"));
        HeadlessTestHelpers.Settle();
        Assert.That(ShownTitles(), Is.EqualTo(("Zebra Titles", "Zebra Titles")));

        InstallTemplatePackage("3.0.0", "Atlas Titles");
        vm.Refresh();
        Assert.That(ShownTitles(), Is.EqualTo(("Atlas Titles", "Atlas Titles")));

        (string Header, string Breadcrumb) ShownTitles() => (vm.Header.Value, vm.BreadcrumbItems[^1].Name);
    }

    private static void OpenSubmenu(FAMenuFlyoutSubItem submenu)
    {
        Assert.That(submenu.Focus(), Is.True);
        TopLevel topLevel = TopLevel.GetTopLevel(submenu)!;
        topLevel.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        topLevel.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        HeadlessTestHelpers.Render(3);
    }

    // Lays the files out the way PackageInstaller leaves them: the extracted package with its nuspec, and
    // the templates directory with the marker that names the package and version it came from.
    private string InstallTemplatePackage(string version = "1.0.0", string title = Title)
    {
        string installed = Path.Combine(Helper.InstallPath, $"{_id}.{version}");
        Directory.CreateDirectory(installed);
        _paths.Add(installed);
        File.WriteAllText(Path.Combine(installed, $"{_id}.{version}.nupkg"), "");
        File.WriteAllText(
            Path.Combine(installed, _id + ".nuspec"),
            $"<package><metadata><id>{_id}</id><version>{version}</version><title>{title}</title><authors>tests</authors><description>tests</description><tags>{PackageKinds.TemplateTag}</tags></metadata></package>");

        string directory = Path.Combine(TemplatesRoot, _id);
        Directory.CreateDirectory(directory);
        _paths.Add(directory);
        File.WriteAllText(
            Path.Combine(directory, ".beutl-package-owner"),
            JsonSerializer.Serialize(new { Name = _id, Version = version, DeploymentId = Guid.NewGuid().ToString("N") }));
        return directory;
    }

    // Writes a template of an element, or of the given object.
    private void WriteTemplate(string path, ICoreSerializable? instance = null)
    {
        if (instance is null)
        {
            var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
            element.AddObject(new RectShape());
            instance = element;
        }

        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(instance, Path.GetFileNameWithoutExtension(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ObjectTemplateItem.ToJson(template).ToJsonString());
        _paths.Add(path);
    }
}
