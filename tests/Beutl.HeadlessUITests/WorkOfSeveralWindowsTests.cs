using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.AiWorkspaceTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.ProxiesTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.Services.Captions;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Generative;
using Beutl.NodeGraph.Nodes.Generative;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

// With several main windows open, what the work of one window asks shows there, also when the user has gone to another one
// meanwhile. Once its window has closed, it ends as if the user had canceled (#5304).
[TestFixture, NonParallelizable]
public sealed class WorkOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum Work
    {
        RenameProject, RenameScene, DeleteProject, CloseWithoutSaving, ChangePackages,
        CompareGenerations, DeleteFile, DeleteProxies, PasteCaptions,
    }

    [AvaloniaTest]
    [TestCase(Work.RenameProject)]
    [TestCase(Work.RenameScene)]
    [TestCase(Work.DeleteProject)]
    [TestCase(Work.CloseWithoutSaving)]
    [TestCase(Work.ChangePackages)]
    [TestCase(Work.CompareGenerations)]
    [TestCase(Work.DeleteFile)]
    [TestCase(Work.DeleteProxies)]
    [TestCase(Work.PasteCaptions)]
    public async Task What_the_work_of_a_window_asks_shows_there_and_ends_with_it(Work work)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        string project = TwoMainWindows.WriteProject("own");
        await TwoMainWindows.OpenProjectAsync(own, project);
        TaskCompletionSource asks = new(), asksTooLate = new();
        Task<bool> confirmed = DoAsync(work, own, project, asks.Task), confirmedTooLate = DoAsync(work, own, project, asksTooLate.Task);

        windows.GoTo(other);
        var text = new TextBox();
        windows.WindowOf(other).Content = text;
        HeadlessTestHelpers.Render();
        Assert.That(text.Focus(), Is.True);
        asks.SetResult();
        await WaitForQuestionAsync(windows.WindowOf(own));
        Assert.Multiple(() =>
        {
            Assert.That(FindQuestion(windows.WindowOf(other)), Is.Null);
            Assert.That(confirmed.IsCompleted, Is.False);
        });

        // Nobody can answer any more.
        await windows.CloseAsync(own);
        Assert.That(await confirmed.WaitAsync(s_timeout), Is.False);

        asksTooLate.SetResult();
        Assert.That(await confirmedTooLate.WaitAsync(s_timeout), Is.False);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(FindQuestion(windows.WindowOf(other)), Is.Null);
            Assert.That(File.Exists(project), Is.True);
        });
    }

    // Does the work of window, which has something to ask once asks has completed. Whether the user said yes.
    private static async Task<bool> DoAsync(Work work, MainViewModel window, string projectFile, Task asks)
    {
        EditViewModel editor = TwoMainWindows.EditorOf(window);
        Scene scene = editor.Scene;
        Project project = window.ProjectService.CurrentProject.Value!;
        AppRuntime runtime = window.Services.GetService(typeof(AppRuntime)) as AppRuntime ?? throw new InvalidOperationException();
        string image = TwoMainWindows.WriteImage(Path.GetDirectoryName(projectFile)!, $"{Guid.NewGuid():N}.png");
        switch (work)
        {
            case Work.RenameProject:
                await asks;
                return await new ProjectDiskRename(window.ProjectService, window.EditorService).RenameAsync(projectFile) is not null;

            case Work.RenameScene:
                await asks;
                return await new SceneDiskRename(window.ProjectService, window.EditorService)
                    .RenameAsync(project, scene) is not null;

            case Work.DeleteProject:
                await asks;
                bool isDeleting = false;
                await new ProjectDiskDeletion(window.ProjectService, window.EditorService).DeleteAsync(projectFile, () =>
                {
                    isDeleting = true;
                    return Task.FromResult(false);
                });
                return isDeleting;

            case Work.CloseWithoutSaving:
                await asks;
                return await window.EditorHost.ConfirmCloseWithoutSavingAsync(projectFile, CancellationToken.None);

            case Work.ChangePackages:
                var packages = new PackageOperationHandler(runtime.ApiApplication, window.EditorService, window.ProjectService);
                await asks;
                return await packages.ShowDialogAsync(new FAContentDialog { PrimaryButtonText = "Yes" })
                       is FAContentDialogResult.Primary;

            case Work.CompareGenerations:
                var picture = new ImageSource();
                picture.ReadFrom(new Uri(image));
                var node = new AiImageGenerationNode();
                node.Generations.Add(new GenerationRecord { Image = { Value = picture } });
                var graph = new GraphModel();
                graph.Nodes.Add(node);
                using (var nodes = new NodeGraphViewModel(graph, editor))
                {
                    await asks;
                    await nodes.Nodes.Single().CompareGenerationsAsync();
                }

                return node.ActiveGeneration is not null;

            case Work.DeleteFile:
                using (var browser = new FileBrowserTabViewModel(editor))
                using (var file = new FileSystemItemViewModel(TestShell.Thumbnails, image, isDirectory: false))
                {
                    await asks;
                    await browser.DeleteItemAsync(file);
                }

                return !File.Exists(image);

            case Work.DeleteProxies:
                using (var proxies = new ProxiesTabViewModel(editor))
                {
                    await asks;
                    return await proxies.ConfirmDeleteAllForProjectAsync(3);
                }

            case Work.PasteCaptions:
                ICaptionTemplateProvider templates = runtime.CaptionCatalog.Templates;
                CaptionTemplate template = templates.GetTemplate(templates.Templates[0].Id);
                await asks;
                return await new CaptionTemplateChooser(editor).ChooseForPasteAsync([template, template]) is not null;

            default:
                throw new ArgumentOutOfRangeException(nameof(work));
        }
    }

    // The window cannot close before the answer, as its projects are opening until then.
    [AvaloniaTest]
    public async Task A_project_for_a_newer_version_says_so_in_the_window_that_opens_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        string file = TwoMainWindows.WriteProject("newer");
        JsonObject json = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
        json["minAppVersion"] = "999.0.0";
        await File.WriteAllTextAsync(file, json.ToJsonString());

        Task<ProjectSession?> opening = own.ProjectService.EnsureSessionAsync(file);
        windows.GoTo(other);
        Control question = await WaitForQuestionAsync(windows.WindowOf(own));
        Assert.That(FindQuestion(windows.WindowOf(other)), Is.Null);

        ((FAContentDialog)question).Hide();
        Assert.That(await opening.WaitAsync(s_timeout), Is.Null);
    }

    // As for a result of the AI, while the folder to start in is looked up.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_picker_opens_in_the_window_of_its_editor_unless_that_one_has_closed(bool closes)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(own, TwoMainWindows.WriteProject("own"));
        var folder = new TaskCompletionSource<IStorageFolder?>();
        Mock<IStorageProvider> pickers = CreatePickers(windows.WindowOf(own)), otherPickers = CreatePickers(windows.WindowOf(other));

        Task<(AiSaveFileDestination? Destination, IStorageFile? File)> picked = AiDialogStorage.PickSaveDestinationAsync(
            TwoMainWindows.EditorOf(own), seam: null, static () => new FilePickerSaveOptions(), WellKnownFolder.Pictures,
            CancellationToken.None);
        windows.GoTo(other);
        if (closes)
            await windows.CloseAsync(own);
        folder.SetResult(null);
        await picked.WaitAsync(s_timeout);

        pickers.Verify(provider => provider.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()),
            closes ? Times.Never : Times.Once);
        otherPickers.VerifyNoOtherCalls();
        Assert.That((await picked).Destination, Is.Null);

        Mock<IStorageProvider> CreatePickers(Window window)
        {
            var provider = new Mock<IStorageProvider>();
            provider.Setup(p => p.TryGetWellKnownFolderAsync(It.IsAny<WellKnownFolder>())).Returns(folder.Task);
            provider.Setup(p => p.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>())).ReturnsAsync((IStorageFile?)null);
            TestStorageProviderFactory.SetProvider(window, provider.Object);
            return provider;
        }
    }

    // It opens at what has the focus, and Avalonia has one for the whole app.
    [AvaloniaTest]
    public async Task The_Git_identity_is_asked_for_in_the_window_of_the_project()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(own, TwoMainWindows.WriteProject("own"));
        windows.GoTo(other);
        Assert.That(MainWindows.FindMainView(windows.WindowOf(other))!.Focus(), Is.True);

        Task<GitIdentity?> identity = own.VersionControl.RequestIdentityAsync!(CancellationToken.None);
        await WaitForQuestionAsync(windows.WindowOf(own));
        Assert.That(FindQuestion(windows.WindowOf(other)), Is.Null);

        await windows.CloseAsync(own);
        Assert.That(await identity.WaitAsync(s_timeout), Is.Null);
    }

    // The tab asks for the command of its window, which the user need not be in.
    [AvaloniaTest]
    public async Task Version_control_is_enabled_by_the_window_of_its_tab()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(own, TwoMainWindows.WriteProject("own"));
        var asked = new List<ICommandWindow>();
        Func<ContextCommandManager?>? before = AppHelper.GetContextCommandManager;
        var commands = new ContextCommandManager(new ContextCommandSettingsStore(new JsonObject(), persist: false), new NotificationService());
        commands.Register(new EnableVersionControl(asked));
        AppHelper.GetContextCommandManager = () => commands;
        try
        {
            using var tab = new VersionControlTabViewModel(VersionControlTabExtension.Instance, TwoMainWindows.EditorOf(own));
            _ = new VersionControlTabView { DataContext = tab };
            windows.GoTo(other);

            await tab.RequestEnableVersionControlAsync().WaitAsync(s_timeout);

            Assert.That(asked, Is.EqualTo(new ICommandWindow[] { own }));
        }
        finally
        {
            AppHelper.GetContextCommandManager = before;
        }
    }

    [AvaloniaTest]
    public async Task A_floating_tool_has_the_menu_and_the_commands_of_the_window_of_its_editor()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(other, TwoMainWindows.WriteProject("other"));
        await TwoMainWindows.OpenProjectAsync(own, TwoMainWindows.WriteProject("own"));
        HeadlessTestHelpers.Render(2);

        // It opens by itself as well, whenever its scene is shown.
        windows.GoTo(other);
        (Window floating, Control tool) = FloatTool(TwoMainWindows.EditorOf(own));
        if (OperatingSystem.IsMacOS())
        {
            NativeMenu view = NativeMenu.GetMenu(floating)!.Items.OfType<NativeMenuItem>()
                .Single(item => item.Header == Strings.View).Menu!;
            Assert.That(view.Items.OfType<NativeMenuItem>().Select(item => item.Command),
                Does.Contain(own.MenuBar.OpenToolWindow).And.Not.Contain(other.MenuBar.OpenToolWindow));
        }

        windows.GoTo(other);
        KeyGesture palette = GetCommandGestureExtension.GetKeyGesture(
            typeof(MainViewExtension), MainViewExtension.ShowCommandPaletteCommandId)!;
        tool.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = palette.Key,
            KeyModifiers = palette.KeyModifiers,
        });
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(own.CommandPalette.IsOpen.Value, Is.True);
            Assert.That(other.CommandPalette.IsOpen.Value, Is.False);
            Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(own), "The palette takes the keys.");
        });
    }

    // As the button of the extensions does once a package change waits for it.
    [AvaloniaTest]
    public async Task A_restart_that_one_window_asks_for_takes_every_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        MainViewModel own = windows[1];
        windows.GoTo(windows[0]);

        await new PackageOperationHandler(windows.Runtime.ApiApplication, own.EditorService, own.ProjectService)
            .RestartAsync().WaitAsync(s_timeout);

        await windows.WaitForAsync("exit");
        Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off of a restart", "exit" }));
        Assert.That(windows.Made.Select(window => window.IsVisible), Is.All.False);
    }

    [AvaloniaTest]
    public async Task The_settings_open_once_and_come_to_the_front_when_another_window_asks_for_them()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel first, MainViewModel second) = (windows[0], windows[1]);
        windows.GoTo(first);
        SettingsDialog settings = HeadlessAppWindow.Create(() =>
        {
            first.MenuBar.ShowSettings.Execute();
            return SettingsDialog.Current!;
        });
        HeadlessTestHelpers.Render(2);

        windows.GoTo(second);
        second.MenuBar.ShowSettings.Execute();
        AssertInFront();

        // From the browser, on its page.
        windows.GoTo(second);
        await new BrowserSettingsHost(second.CreateSettingsDialog).OpenBrowserSettingsAsync(windows.WindowOf(second))
            .WaitAsync(s_timeout);
        AssertInFront();
        Assert.That(settings.FindControl<FAFrame>("frame")!.Content, Is.TypeOf<BrowserSettingsPage>());

        settings.Close();
        HeadlessTestHelpers.Settle();

        void AssertInFront()
        {
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(windows.Lifetime.Windows.OfType<SettingsDialog>(), Is.EqualTo(new[] { settings }));
                Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(first), "The settings are in front, over the first window.");
            });
        }
    }

    [AvaloniaTest]
    public async Task A_tool_window_that_opens_once_comes_to_the_front_when_another_window_asks_for_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel first, MainViewModel second) = (windows[0], windows[1]);
        var extension = new ToolThatOpensOnce();
        windows.GoTo(first);
        first.MenuBar.OpenToolWindow.Execute(extension);
        HeadlessTestHelpers.Settle();
        Window tool = windows.WindowOf(first).OwnedWindows.OfType<Window>().Single();
        tool.WindowState = WindowState.Minimized;

        windows.GoTo(second);
        second.MenuBar.OpenToolWindow.Execute(extension);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(windows.WindowOf(second).OwnedWindows, Is.Empty);
            Assert.That(tool.WindowState, Is.EqualTo(WindowState.Normal));
            Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(first), "The tool is in front, over the first window.");
        });

        // It goes with its window, and opens over the one that asks for it next.
        await windows.CloseAsync(first);
        second.MenuBar.OpenToolWindow.Execute(extension);
        HeadlessTestHelpers.Settle();
        Assert.That(windows.WindowOf(second).OwnedWindows, Has.Count.EqualTo(1));
    }

    private static async Task<Control> WaitForQuestionAsync(Window window)
    {
        Control? question = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            question = FindQuestion(window);
            return question is not null;
        }, s_timeout, "The question does not show in its window.");
        return question!;
    }

    // Popups are in the window that opens them in the headless platform.
    private static Control? FindQuestion(Window window)
        => window.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(static control => control is FAContentDialog or FAPickerFlyoutPresenter or FAMenuFlyoutPresenter);

    // The first tool of the editor, in a window of its own.
    private static (Window Window, Control Tool) FloatTool(EditViewModel editor)
    {
        BeutlDockFactory factory = editor.DockHost.Factory;
        BeutlToolDockable tool = factory.EnumerateTools().First();
        factory.SplitToWindow((IDock)tool.Owner!, tool, 20, 20, 500, 400, null);
        HeadlessTestHelpers.Render(2);
        var window = (Window)factory.FindRoot(tool, _ => true)!.Window!.Host!;
        var content = (Control)window.GetVisualDescendants().OfType<ToolTabContent>()
            .Single(view => ReferenceEquals(view.DataContext, tool)).Content!;
        return (window, content);
    }

    private sealed class EnableVersionControl(List<ICommandWindow> asked) : ViewExtension
    {
        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            new ContextCommandDefinition<ICommandWindow>("main.enableVersionControl")
            {
                ExecuteOnAsync = (window, _) =>
                {
                    asked.Add(window);
                    return Task.CompletedTask;
                },
            },
        ];
    }

    private sealed class ToolThatOpensOnce : ToolWindowExtension
    {
        public override string DisplayName => "Tool";

        public override ToolWindowMode Mode => ToolWindowMode.Window;

        public override bool TryCreateContent([NotNullWhen(true)] out Window? window)
        {
            window = new Window();
            return true;
        }

        public override bool TryCreateContext([NotNullWhen(true)] out IToolWindowContext? context)
        {
            var tool = new Mock<IToolWindowContext>();
            tool.Setup(t => t.Header).Returns("Tool");
            context = tool.Object;
            return true;
        }
    }
}
