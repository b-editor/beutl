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
// shows the name the store has for the package in its place, and offers its templates in a submenu of their own.
[TestFixture, NonParallelizable]
public sealed class PackageDataDisplayTests
{
    private const string StoreName = "Neon Titles";

    private readonly List<string> _paths = [];
    private string _id = null!;

    private static string TemplatesRoot => BeutlEnvironment.GetTemplatesDirectoryPath();

    [SetUp]
    public void SetUp()
    {
        // A name is remembered per package for the whole run, so each test installs a package of its own.
        _id = $"Beutl.Package.DisplayTest.{Guid.NewGuid():N}";
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string path in _paths)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else if (File.Exists(path))
                File.Delete(path);
        }

        _paths.Clear();
        TestShell.Templates.RefreshFromFileSystem();
    }

    [AvaloniaTest]
    public async Task Add_from_template_offers_a_submenu_per_directory_and_names_a_package_by_its_store_name()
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
            "package-template-menu",
            MediaTime.FromSeconds(10),
            width: 1280,
            theme: ThemeVariant.Dark
        );
        host.Window.Height = 620;
        HeadlessTestHelpers.Render(5);
        var menu = (FAMenuFlyout)host.Timeline.ContextFlyout!;
        HeadlessTestHelpers.Click(host.Timeline, new Point(40, 100), MouseButton.Right, move: true, ticks: 5);
        Assert.That(menu.IsOpen, Is.True);

        FAMenuFlyoutSubItem add = menu
            .Items.OfType<FAMenuFlyoutSubItem>()
            .Single(item => item.Text == Strings.AddFromTemplate);
        FAMenuFlyoutSubItem pack = add.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == StoreName);
        Assert.Multiple(() =>
        {
            Assert.That(add.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.Text), Does.Not.Contain(_id));
            // The user's own template stays one click away, after the submenus.
            Assert.That(add.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text), Does.Contain(own));
            Assert.That(
                add.Items.Cast<object>().SkipWhile(item => item is FAMenuFlyoutSubItem),
                Has.All.InstanceOf<FAMenuFlyoutItem>()
            );
            Assert.That(
                pack.Items.Cast<object>().Select(item => ((FAMenuFlyoutSubItem)item).Text),
                Is.EqualTo(new[] { "Lower thirds", "Titles" })
            );
        });
        FAMenuFlyoutSubItem titles = pack.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == "Titles");
        Assert.That(
            titles.Items.Cast<object>().Select(item => ((FAMenuFlyoutItem)item).Text),
            Is.EquivalentTo(new[] { "Neon intro", "Neon outro" })
        );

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

    // Packages released without renaming the release all carry the same nuspec title. Each submenu takes the
    // name the store has for its package, and the package ID while the store has not answered.
    [AvaloniaTest]
    public async Task Packages_whose_releases_share_a_title_get_submenus_of_their_own_names()
    {
        // IDs of the length real ones have, so that the one shown fits the menu.
        string suffix = _id[^6..];
        string unanswered = $"Example.Countdowns.{suffix}";
        WriteTemplate(Path.Combine(InstallTemplatePackage("Font Pack", $"Example.Fonts.{suffix}"), "Font swap.json"));
        WriteTemplate(
            Path.Combine(InstallTemplatePackage("Lower Thirds", $"Example.LowerThirds.{suffix}"), "Name tag.json")
        );
        WriteTemplate(Path.Combine(InstallTemplatePackage(null, unanswered), "Countdown.json"));
        TestShell.Templates.RefreshFromFileSystem();

        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "package-template-names",
            MediaTime.FromSeconds(10),
            width: 1280,
            theme: ThemeVariant.Dark
        );
        host.Window.Height = 620;
        HeadlessTestHelpers.Render(5);
        var menu = (FAMenuFlyout)host.Timeline.ContextFlyout!;
        HeadlessTestHelpers.Click(host.Timeline, new Point(40, 100), MouseButton.Right, move: true, ticks: 5);
        Assert.That(menu.IsOpen, Is.True);

        FAMenuFlyoutSubItem add = menu
            .Items.OfType<FAMenuFlyoutSubItem>()
            .Single(item => item.Text == Strings.AddFromTemplate);
        Assert.That(
            add.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.Text),
            Is.EquivalentTo(new[] { "Font Pack", "Lower Thirds", unanswered })
        );

        OpenSubmenu(add);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(PackageDataDisplayTests), "packages-named-apart");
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
        [
            TestShell.Templates.TryLoadFromFile(intro)!,
            TestShell.Templates.TryLoadFromFile(outro)!,
        ];

        ObjectTemplateFolder menu = ObjectTemplateFolder.Create(TestShell.Templates, templates).SkipSingleFolders();

        Assert.Multiple(() =>
        {
            Assert.That(menu.Name, Is.EqualTo(StoreName));
            Assert.That(menu.Folders, Is.Empty);
            Assert.That(
                menu.Templates.Select(template => template.Name.Value),
                Is.EqualTo(new[] { "Neon intro", "Neon outro" })
            );
        });
    }

    [AvaloniaTest]
    public void File_tab_shows_a_package_directory_by_the_package_name()
    {
        string package = InstallTemplatePackage();
        WriteTemplate(Path.Combine(package, "Neon intro.json"));
        // By ID the package sorts before this folder; by the name it shows, after it.
        string folder = Path.Combine(TemplatesRoot, "Clips " + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        _paths.Add(folder);

        var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object);
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 460,
            Height = 320,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            vm.ViewMode.Value = FileBrowserViewMode.List;
            vm.RootPath.Value = TemplatesRoot;
            window.Show();
            HeadlessTestHelpers.Render(5);

            FileSystemItemViewModel item = vm.Items.Single(x => x.FullPath == package);
            Assert.Multiple(() =>
            {
                Assert.That(item.Name.Value, Is.EqualTo(StoreName));
                Assert.That(
                    view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                    Does.Contain(StoreName)
                );
                Assert.That(
                    view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                    Does.Not.Contain(_id)
                );
                Assert.That(
                    vm.Items.Where(x => x.FullPath == package || x.FullPath == folder).Select(x => x.FullPath),
                    Is.EqualTo(new[] { folder, package })
                );
            });
            HeadlessCapture.SaveIfRequested(window, nameof(PackageDataDisplayTests), "file-tab-list");

            // Renaming works on the directory, so it starts from the name on disk.
            Border border = view.GetVisualDescendants()
                .OfType<Border>()
                .Single(x => x.Classes.Contains("file-item") && ReferenceEquals(x.DataContext, item));
            Point point = border.TranslatePoint(new Point(8, border.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            var menu = (FAMenuFlyout)border.ContextFlyout!;
            Assert.That(menu.IsOpen, Is.True);
            menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(x => x.Text == Strings.RenameMenu)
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
                Assert.That(vm.BreadcrumbItems[^1].Name, Is.EqualTo(StoreName));
                Assert.That(vm.BreadcrumbItems[^1].FullPath, Is.EqualTo(package));
                Assert.That(vm.Header.Value, Is.EqualTo(StoreName));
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
        await adder.AddAsync(
            [
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        Element element = editor.Scene.Children.First();
        var rect = (RectShape)element.Objects[0];
        using var model = new ElementPropertyTabViewModel(editor);
        model.Element.Value = element;
        model.Items[0].IsExpanded.Value = true;
        var view = new ElementPropertyTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 480,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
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

            FAMenuFlyoutSubItem apply = menu
                .Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => item.Text == Strings.ApplyTemplate);
            FAMenuFlyoutSubItem pack = apply.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == StoreName);
            Assert.Multiple(() =>
            {
                Assert.That(apply.IsVisible && apply.IsEnabled, Is.True);
                Assert.That(
                    pack.Items.Cast<object>().Select(item => ((FAMenuFlyoutItem)item).Text),
                    Is.EqualTo(new[] { "Neon red" })
                );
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

    // The store answers after the tab is drawn, and no file changes when it does: the row stays, and takes
    // the name and its place.
    [AvaloniaTest]
    public async Task An_open_file_tab_takes_the_name_the_store_reports()
    {
        string package = InstallTemplatePackage(storeName: null);
        // The package ID sorts before this folder; the name sorts after it.
        string folder = Path.Combine(TemplatesRoot, "Pack " + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        _paths.Add(folder);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Native events stay off, so that no file notification reaches the tab.
        using var watcher = new DirectoryWatcherService(
            TimeSpan.Zero,
            action => Dispatcher.UIThread.Post(action),
            _ => started.TrySetResult()
        );
        using var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, watcher);
        vm.ViewMode.Value = FileBrowserViewMode.List;
        vm.RootPath.Value = TemplatesRoot;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        FileSystemItemViewModel item = vm.Items.Single(x => x.FullPath == package);
        // Until then the nuspec's title, the name of a release, is not shown in its place.
        Assert.That(ShownOrder(), Is.EqualTo(new[] { _id, Path.GetFileName(folder) }));

        // The update check reports from its own thread.
        await Task.Run(() => PackageDisplayNames.Default.Remember(_id, "Zebra Titles"));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(vm.Items.Single(x => x.FullPath == package), Is.SameAs(item));
            Assert.That(ShownOrder(), Is.EqualTo(new[] { Path.GetFileName(folder), "Zebra Titles" }));
        });

        string[] ShownOrder() =>
            vm.Items.Where(x => x.FullPath == package || x.FullPath == folder).Select(x => x.Name.Value).ToArray();
    }

    // The header and the breadcrumb name the directory the way its row does, so they follow the store too.
    [AvaloniaTest]
    public async Task An_open_package_directory_takes_the_store_name_in_its_header_and_breadcrumb()
    {
        string package = InstallTemplatePackage(storeName: null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new DirectoryWatcherService(
            TimeSpan.Zero,
            action => Dispatcher.UIThread.Post(action),
            _ => started.TrySetResult()
        );
        using var vm = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, watcher);
        vm.RootPath.Value = package;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(ShownNames(), Is.EqualTo((_id, _id)));

        PackageDisplayNames.Default.Remember(_id, StoreName);
        HeadlessTestHelpers.Settle();
        Assert.That(ShownNames(), Is.EqualTo((StoreName, StoreName)));

        // The package is renamed in the store.
        PackageDisplayNames.Default.Remember(_id, "Zebra Titles");
        HeadlessTestHelpers.Settle();
        Assert.That(ShownNames(), Is.EqualTo(("Zebra Titles", "Zebra Titles")));

        (string Header, string Breadcrumb) ShownNames() => (vm.Header.Value, vm.BreadcrumbItems[^1].Name);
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
    // the templates directory with the marker that names the package and version it came from. The name is
    // the one the store answers with; the nuspec's title is what the store writes there, the release's name.
    private string InstallTemplatePackage(string? storeName = StoreName, string? id = null)
    {
        const string version = "1.0.0";
        id ??= _id;
        string installed = Path.Combine(Helper.InstallPath, $"{id}.{version}");
        Directory.CreateDirectory(installed);
        _paths.Add(installed);
        File.WriteAllText(Path.Combine(installed, $"{id}.{version}.nupkg"), "");
        File.WriteAllText(
            Path.Combine(installed, id + ".nuspec"),
            $"<package><metadata><id>{id}</id><version>{version}</version><title>New release</title><authors>tests</authors><description>tests</description><tags>{PackageKinds.TemplateTag}</tags></metadata></package>"
        );

        string directory = Path.Combine(TemplatesRoot, id);
        Directory.CreateDirectory(directory);
        _paths.Add(directory);
        File.WriteAllText(
            Path.Combine(directory, ".beutl-package-owner"),
            JsonSerializer.Serialize(
                new
                {
                    Name = id,
                    Version = version,
                    DeploymentId = Guid.NewGuid().ToString("N"),
                }
            )
        );
        if (storeName is not null)
            PackageDisplayNames.Default.Remember(id, storeName);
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

        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(
            instance,
            Path.GetFileNameWithoutExtension(path)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ObjectTemplateItem.ToJson(template).ToJsonString());
        _paths.Add(path);
    }
}
