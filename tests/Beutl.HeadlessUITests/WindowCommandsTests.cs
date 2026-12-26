using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ColorScopesTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.DockLayoutTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Pages;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dialogs;
using Beutl.Views.Tutorial;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Reactive.Bindings;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The commands of two windows on the services of one main window: its own, and those of a window that keeps to another scene
// of the project, as #5306 is to show one. What is used in a window acts on the scene in that window.
[TestFixture, NonParallelizable]
public sealed class WindowCommandsTests
{
    private bool _autoSaveWasSuppressed;

    // Left to itself, an auto-save would write the scenes that a save in the other window must leave alone.
    [SetUp]
    public void SuppressAutoSave()
    {
        _autoSaveWasSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreAutoSave() => EditViewModel.IsAutoSaveSuppressedForTesting = _autoSaveWasSuppressed;

    // Prepare makes an editor ready for the command, and HasRun tells whether the command then ran on that editor.
    private sealed record SceneCommand(string Name, Func<EditViewModel, Task> Prepare, Func<EditViewModel, bool> HasRun)
    {
        // The headers from the menu down to the entry.
        public Func<string[]>? Entry { get; init; }

        public string? PaletteId { get; init; }
    }

    private static readonly SceneCommand[] s_commands =
    [
        new("Undo", Mark, editor => editor.Scene.Markers.Count == 0)
        {
            Entry = () => [Strings.Edit, Strings.Undo],
            PaletteId = "main.undo",
        },
        new("Redo", MarkAndUndo, editor => editor.Scene.Markers.Count == 1)
        {
            Entry = () => [Strings.Edit, Strings.Redo],
            PaletteId = "main.redo",
        },
        new("Save", Mark, editor => !editor.HasUnsavedSceneChanges)
        {
            Entry = () => [Strings.File, Strings.Save],
            PaletteId = "main.save",
        },
        new("Cut", AddSelectedClip, editor => editor.Scene.Children.Count == 0)
        {
            Entry = () => [Strings.Edit, Strings.Cut],
            PaletteId = "MenuBar.CutLayer",
        },
        new("Paste", CutClip, editor => editor.Scene.Children.Count == 1)
        {
            Entry = () => [Strings.Edit, Strings.Paste],
            PaletteId = "MenuBar.PasteLayer",
        },
        new("Delete", AddSelectedClip, editor => editor.Scene.Children.Count == 0)
        {
            Entry = () => [Strings.Edit, Strings.Delete],
            PaletteId = "MenuBar.DeleteLayer",
        },
        new("Select All", AddClip, editor => Selection(editor).SelectedElements.Count == 1)
        {
            Entry = () => [Strings.Edit, Strings.SelectAll],
            PaletteId = "timeline.selectAll",
        },
        // The palette opens the tab that a command needs.
        new("Select All with the timeline closed", AddClipAndCloseTimeline, editor =>
            Selection(editor).SelectedElements.Count == 1
        )
        {
            PaletteId = "timeline.selectAll",
        },
        new("Scene Settings", Nothing, editor => editor.FindToolTab<SceneSettingsTabViewModel>() is not null)
        {
            Entry = () => [Strings.Scene, Strings.SceneSettings],
            PaletteId = "MenuBar.ShowSceneSettings",
        },
        new("Reset Dock Layout", OpenDockLayoutTab, editor => !HasTool<DockLayoutTabExtension>(editor))
        {
            Entry = () => [Strings.View, Strings.ResetDockLayout],
            PaletteId = "MenuBar.ResetDockLayout",
        },
        new("Apply Dock Layout", Nothing, HasTool<AgentTabExtension>)
        {
            Entry = () =>
                [Strings.View, Strings.ApplyDockLayout, BuiltInDockLayouts.GetDisplayName(BuiltInDockLayout.Agent)],
        },
        new("a tool tab", Nothing, HasTool<ColorScopesTabExtension>)
        {
            Entry = () => [Strings.View, Strings.Tools, ColorScopesTabExtension.Instance.Header!],
        },
        new("Toggle Marker", Nothing, editor => editor.Scene.Markers.Count == 1)
        {
            Entry = () => [Strings.Scene, Strings.Markers, Strings.ToggleMarker],
            PaletteId = "editor.toggleMarker",
        },
        new("Organize Project Assets", Nothing, ShowsProjectAssets)
        {
            Entry = () => [Strings.File, ProjectAssetsStrings.MenuLabel],
        },
    ];

    private static IEnumerable<string> MenuCommands =>
        s_commands.Where(command => command.Entry is not null).Select(command => command.Name);

    private static IEnumerable<string> PaletteCommands =>
        s_commands.Where(command => command.PaletteId is not null).Select(command => command.Name);

    [AvaloniaTest]
    [TestCaseSource(nameof(MenuCommands))]
    public async Task A_menu_entry_acts_on_the_scene_of_its_window(string name)
    {
        SceneCommand command = s_commands.Single(command => command.Name == name);

        await AssertActsOnTheSceneOfItsWindowAsync(command, commands => RunAsync(Entry(commands, command.Entry!())));
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(PaletteCommands))]
    public async Task A_palette_command_acts_on_the_scene_of_its_window(string name)
    {
        SceneCommand command = s_commands.Single(command => command.Name == name);

        await AssertActsOnTheSceneOfItsWindowAsync(command, commands =>
            RunFromPaletteAsync(commands, command.PaletteId!)
        );
    }

    // In the second window first, while the scene in the main window is as ready for the command as the other one.
    private static async Task AssertActsOnTheSceneOfItsWindowAsync(SceneCommand command, Func<WindowCommands, Task> run)
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        await command.Prepare(main);
        await command.Prepare(second);
        HeadlessTestHelpers.Settle();
        Assert.That((command.HasRun(main), command.HasRun(second)), Is.EqualTo((false, false)), "Before the command");

        string mainBefore = Describe(main);
        await run(windows.Second.Commands);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => command.HasRun(second),
            message: "It did not run in the second window."
        );
        HeadlessTestHelpers.Settle();
        Assert.That(Describe(main), Is.EqualTo(mainBefore), "The scene in the main window");

        string secondBefore = Describe(second);
        await run(Main.Commands);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => command.HasRun(main),
            message: "It did not run in the main window."
        );
        HeadlessTestHelpers.Settle();
        Assert.That(Describe(second), Is.EqualTo(secondBefore), "The scene in the second window");
        Assert.That(windows.Second.ShownElsewhere, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Copy_takes_the_clips_selected_in_the_scene_of_its_window([Values] bool fromPalette)
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        await AddClipAsync(main, () => new RectShape(), select: true);
        await AddClipAsync(second, () => new EllipseShape(), select: true);

        await CopyAsync(windows.Second.Commands);
        await PasteIntoTheSecondSceneAsync();
        Assert.That(Shapes(second), Is.EquivalentTo(new[] { typeof(EllipseShape), typeof(EllipseShape) }));

        await CopyAsync(Main.Commands);
        await PasteIntoTheSecondSceneAsync();
        Assert.That(
            Shapes(second),
            Is.EquivalentTo(new[] { typeof(EllipseShape), typeof(EllipseShape), typeof(RectShape) })
        );
        Assert.That(Shapes(main), Is.EqualTo(new[] { typeof(RectShape) }));

        Task CopyAsync(WindowCommands commands) =>
            fromPalette
                ? RunFromPaletteAsync(commands, "MenuBar.CopyLayer")
                : RunAsync(Entry(commands, Strings.Edit, Strings.Copy));

        async Task PasteIntoTheSecondSceneAsync()
        {
            await RunAsync(Entry(windows.Second.Commands, Strings.Edit, Strings.Paste));
            HeadlessTestHelpers.Settle();
        }

        static Type[] Shapes(EditViewModel editor) =>
            [
                .. editor
                    .Scene.Children.SelectMany(element => element.Objects.OfType<Shape>())
                    .Select(shape => shape.GetType()),
            ];
    }

    // Its dialog takes no window, so this stands in for it.
    [AvaloniaTest]
    public async Task Rename_Scene_is_for_the_scene_of_its_window()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        string main = EditorOf(Main).Scene.Uri!.LocalPath;
        string second = EditorOf(windows.Second).Scene.Uri!.LocalPath;
        var asked = new List<string>();
        Func<SceneDiskRenameTarget, Task<string?>>? prompt = Main.SceneDiskRename.PromptNewNameAsync;
        Main.SceneDiskRename.PromptNewNameAsync = target =>
        {
            asked.Add(target.SceneFile);
            return Task.FromResult<string?>(null);
        };
        try
        {
            await RunAsync(Entry(windows.Second.Commands, Strings.Scene, Strings.RenameSceneMenu));
            await HeadlessTestHelpers.WaitUntilAsync(() => asked.Count == 1);
            await RunFromPaletteAsync(windows.Second.Commands, "main.renameScene");
            await HeadlessTestHelpers.WaitUntilAsync(() => asked.Count == 2);
            await RunAsync(Entry(Main.Commands, Strings.Scene, Strings.RenameSceneMenu));
            await HeadlessTestHelpers.WaitUntilAsync(() => asked.Count == 3);
        }
        finally
        {
            Main.SceneDiskRename.PromptNewNameAsync = prompt;
        }

        Assert.That(asked, Is.EqualTo(new[] { second, second, main }));
    }

    [AvaloniaTest]
    public async Task A_key_runs_the_command_of_the_window_it_is_pressed_in()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        await Mark(main);
        await Mark(second);
        using var mainWindow = new KeyWindow(Main);
        using var secondWindow = new KeyWindow(windows.Second);

        string mainBefore = Describe(main);
        secondWindow.Press("main.save");
        await HeadlessTestHelpers.WaitUntilAsync(() => !second.HasUnsavedSceneChanges, message: "Save");
        secondWindow.Press("main.undo");
        await HeadlessTestHelpers.WaitUntilAsync(() => second.Scene.Markers.Count == 0, message: "Undo");
        secondWindow.Press("main.redo");
        await HeadlessTestHelpers.WaitUntilAsync(() => second.Scene.Markers.Count == 1, message: "Redo");
        Assert.That(Describe(main), Is.EqualTo(mainBefore));

        string secondBefore = Describe(second);
        mainWindow.Press("main.undo");
        await HeadlessTestHelpers.WaitUntilAsync(
            () => main.Scene.Markers.Count == 0,
            message: "Undo in the main window"
        );
        Assert.That(Describe(second), Is.EqualTo(secondBefore));

        secondWindow.Press(MainViewExtension.ShowCommandPaletteCommandId);
        Assert.That(
            (windows.Second.Commands.CommandPalette.IsOpen.Value, Main.CommandPalette.IsOpen.Value),
            Is.EqualTo((true, false))
        );
        windows.Second.Commands.CommandPalette.Close();

        secondWindow.Press(MainViewExtension.CreateToolTabCommandId);
        Assert.That(
            (windows.Second.Commands.TabSwitcher.IsOpen.Value, Main.TabSwitcher.IsOpen.Value),
            Is.EqualTo((true, false))
        );
    }

    [AvaloniaTest]
    public async Task Suspending_an_editor_disables_the_commands_of_its_window_only([Values] bool second)
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        (ICommandWindow suspended, ICommandWindow other) = InOrder(windows, second);
        suspended.Commands.CommandPalette.Open();
        other.Commands.CommandPalette.Open();
        var changed = new List<ICommandWindow>();
        using IDisposable suspendedChanges = suspended.CanExecuteChanged.Subscribe(_ => changed.Add(suspended));
        using IDisposable otherChanges = other.CanExecuteChanged.Subscribe(_ => changed.Add(other));
        HeadlessTestHelpers.Settle();
        Assert.That(NeedAnEnabledEditor(suspended).Concat(NeedAnEnabledEditor(other)), Is.All.True);
        changed.Clear();

        using (TestShell.Editor.SuspendEditor(EditorOf(suspended)))
        {
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(NeedAnEnabledEditor(suspended), Is.All.False);
                Assert.That(NeedAnEnabledEditor(other), Is.All.True);
                Assert.That(changed, Is.Not.Empty.And.All.SameAs(suspended), "The windows that tell of a change");
            }

            // An open palette follows.
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !IsListedAsEnabled(suspended, MainViewExtension.CreateToolTabCommandId),
                message: "Suspended"
            );
            Assert.That(IsListedAsEnabled(other, MainViewExtension.CreateToolTabCommandId), Is.True);
        }

        HeadlessTestHelpers.Settle();
        Assert.That(NeedAnEnabledEditor(suspended).Concat(NeedAnEnabledEditor(other)), Is.All.True);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => IsListedAsEnabled(suspended, MainViewExtension.CreateToolTabCommandId),
            message: "Resumed"
        );
    }

    [AvaloniaTest]
    public async Task Closing_a_scene_disables_the_scene_commands_of_its_window_only([Values] bool second)
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        (ICommandWindow closed, ICommandWindow other) = InOrder(windows, second);
        closed.Commands.CommandPalette.Open();
        other.Commands.CommandPalette.Open();
        HeadlessTestHelpers.Settle();
        Assert.That(NeedAScene(closed).Concat(NeedAScene(other)), Is.All.True);

        EditorTabItem tab = closed.Commands.ShownTab.Value!;
        if (!second)
            TestShell.Editor.SelectedTabItem.Value = null;
        await TestShell.Editor.CloseTabItem(tab, saveChanges: false);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(closed.Commands.ShownTab.Value, Is.Null);
            Assert.That(NeedAScene(closed), Is.All.False);
            Assert.That(NeedAScene(other), Is.All.True);
            // An open palette lists the commands of the editor in its window.
            Assert.That(Lists(closed, "editor.toggleMarker"), Is.False);
            Assert.That(Lists(other, "editor.toggleMarker"), Is.True);
        }

        static bool Lists(ICommandWindow window, string id) =>
            window.Commands.CommandPalette.FilteredCommands.Any(item => item.Command.Id == id);
    }

    [AvaloniaTest]
    public async Task Only_the_main_window_follows_the_scene_selected_there()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel first = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        Scene third = AddScene(windows.Project, "third");

        TestShell.Editor.ActivateTabItem(third);
        HeadlessTestHelpers.Settle();

        Assert.That(EditorOf(Main).Scene, Is.SameAs(third));
        Assert.That(EditorOf(windows.Second), Is.SameAs(second));
        await RunAsync(Entry(Main.Commands, Strings.Scene, Strings.Markers, Strings.ToggleMarker));
        await RunAsync(Entry(windows.Second.Commands, Strings.Scene, Strings.Markers, Strings.ToggleMarker));
        Assert.That(
            (first.Scene.Markers.Count, second.Scene.Markers.Count, third.Markers.Count),
            Is.EqualTo((0, 1, 1))
        );
    }

    // A save waits for its turn behind an auto-save or a version-control operation, and the main window can show another scene
    // by then.
    [AvaloniaTest]
    public async Task A_save_that_waited_saves_the_scene_of_its_window([Values] bool second)
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        Scene third = AddScene(windows.Project, "third");
        EditViewModel[] editors = [EditorOf(Main), EditorOf(windows.Second), EditorOf(third)];
        foreach (EditViewModel editor in editors)
            await Mark(editor);
        Assert.That(editors.Select(editor => editor.HasUnsavedSceneChanges), Is.All.True);

        Task save;
        using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            save = (second ? windows.Second.Commands : Main.Commands).MenuBar.Save.ExecuteAsync();
            HeadlessTestHelpers.Settle();
            Assert.That(save.IsCompleted, Is.False, "The save waits.");
            TestShell.Editor.ActivateTabItem(third);
        }

        await save;

        // The main window saves the scene it shows when the save has its turn, as it did before there were two windows.
        Assert.That(
            editors.Select(editor => editor.HasUnsavedSceneChanges),
            Is.EqualTo(second ? new[] { true, false, true } : new[] { true, true, false })
        );
    }

    // A version-control operation closes the project and opens it again, which gives the scene another tab and another editor.
    [AvaloniaTest]
    public async Task A_window_goes_on_with_the_tab_that_replaces_the_one_of_its_scene()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        string projectFile = windows.Project.Uri!.LocalPath;
        EditViewModel before = EditorOf(windows.Second);
        Uri sceneFile = before.Scene.Uri!;

        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(windows.Second.Commands.ShownTab.Value, Is.Null);
        Assert.That(NeedAScene(windows.Second), Is.All.False);

        await TestShell.Project.OpenProject(projectFile);
        HeadlessTestHelpers.Settle();
        EditViewModel after = EditorOf(windows.Second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after, Is.Not.SameAs(before));
            Assert.That(after.Scene.Uri, Is.EqualTo(sceneFile));
            Assert.That(NeedAScene(windows.Second), Is.All.True);
            Assert.That(NeedAnEnabledEditor(windows.Second), Is.All.True);
        }

        EditViewModel main = EditorOf(Main);
        string mainBefore = Describe(main);
        await RunAsync(Entry(windows.Second.Commands, Strings.Scene, Strings.Markers, Strings.ToggleMarker));
        await RunAsync(Entry(windows.Second.Commands, Strings.File, Strings.Save));
        Assert.That((after.Scene.Markers.Count, after.HasUnsavedSceneChanges), Is.EqualTo((1, false)));
        await RunFromPaletteAsync(windows.Second.Commands, "main.undo");
        Assert.That(after.Scene.Markers, Is.Empty);
        Assert.That(Describe(main), Is.EqualTo(mainBefore));

        // The commands follow the state of the new editor too.
        using (TestShell.Editor.SuspendEditor(after))
        {
            HeadlessTestHelpers.Settle();
            Assert.That(NeedAnEnabledEditor(windows.Second), Is.All.False);
        }
    }

    // With no scene to act on, no command falls back on the one in the main window.
    [AvaloniaTest]
    public async Task The_commands_of_a_window_without_its_scene_leave_the_main_window_alone()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        WindowCommands commands = windows.Second.Commands;
        EditViewModel main = EditorOf(Main);
        await Mark(main);
        await AddSelectedClip(main);
        await TestShell.Editor.CloseTabItem(commands.ShownTab.Value!, saveChanges: false);
        HeadlessTestHelpers.Settle();
        string mainBefore = Describe(main);
        int removals = 0;
        using IDisposable removal = commands.MenuBar.RemoveFromProject.Subscribe(_ => removals++);

        foreach (SceneCommand command in s_commands.Where(command => command.Name != "Organize Project Assets"))
        {
            if (command.Entry is { } headers)
                await RunIfEnabledAsync(Entry(commands, headers()));
            if (command.PaletteId is { } id && id.StartsWith("main.", StringComparison.Ordinal))
                await MainViewExtension.Instance.RunAsync(windows.Second, new ContextCommandExecution(id));
            HeadlessTestHelpers.Settle();
            Assert.That(Describe(main), Is.EqualTo(mainBefore), command.Name);
        }

        // These would ask first. Their dialog is for the scene that the window does not have.
        await RunIfEnabledAsync(Entry(commands, Strings.Scene, Strings.RenameSceneMenu));
        await RunIfEnabledAsync(Entry(commands, Strings.Scene, Strings.RemoveFromProjectMenu));
        await RunIfEnabledAsync(Entry(commands, Strings.File, Strings.RemoveSceneFromProjectMenu));
        bool closesWindow = false;
        commands.CloseTab(() => closesWindow = true);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(main), Is.EqualTo(mainBefore));
            Assert.That(removals, Is.Zero);
            Assert.That(closesWindow, Is.True);
            Assert.That(TestShell.Editor.TabItems.Select(tab => tab.Context.Value), Is.EqualTo(new[] { main }));
            Assert.That(windows.Second.ShownElsewhere, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_file_opened_in_a_window_that_keeps_to_its_scene_shows_elsewhere()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        Scene third = AddScene(windows.Project, "third");
        string file = third.Uri!.LocalPath;

        windows.Second.Commands.MenuBar.OpenRecentFile.Execute(file);
        Assert.That(windows.Second.ShownElsewhere, Is.EqualTo(new CoreObject[] { third }));
        Assert.That((EditorOf(Main), EditorOf(windows.Second)), Is.EqualTo((main, second)));

        Main.MenuBar.OpenRecentFile.Execute(file);
        Assert.That((EditorOf(Main).Scene, EditorOf(windows.Second)), Is.EqualTo((third, second)));
        Assert.That(windows.Second.ShownElsewhere, Has.Count.EqualTo(1));
    }

    // The main window opens the project's first scene for them when it shows none. Another window has that scene shown.
    [AvaloniaTest]
    public async Task The_assets_open_in_the_first_scene_of_the_project_for_a_window_without_one()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        await TestShell.Editor.CloseTabItem(windows.Second.Commands.ShownTab.Value!, saveChanges: false);
        HeadlessTestHelpers.Settle();

        await RunAsync(Entry(windows.Second.Commands, Strings.File, ProjectAssetsStrings.MenuLabel));

        Assert.That(windows.Second.ShownElsewhere, Is.EqualTo(new CoreObject[] { main.Scene }));
        Assert.That(ShowsProjectAssets(main), Is.True);
    }

    [AvaloniaTest]
    public async Task The_tab_switcher_lists_the_tool_tabs_of_the_scene_in_its_window()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        EditViewModel main = EditorOf(Main);
        EditViewModel second = EditorOf(windows.Second);
        EditorTabItem mainTab = Main.Commands.ShownTab.Value!;
        EditorTabItem secondTab = windows.Second.Commands.ShownTab.Value!;
        await OpenDockLayoutTab(second);
        TabSwitcherViewModel switcher = windows.Second.Commands.TabSwitcher;

        Assert.That(switcher.Begin(TabSwitcherGroup.Tools, 1, KeyModifiers.None), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(switcher.Tools.Select(item => item.Tool), Is.EquivalentTo(ToolsOf(second)));
            Assert.That(
                switcher.NewTools.Select(item => item.Extension),
                Does.Not.Contain(DockLayoutTabExtension.Instance)
            );
            Assert.That(
                switcher.Documents.Select(item => item.Document),
                Is.EqualTo(new[] { secondTab, mainTab }),
                "The scene of the window comes first."
            );
            Assert.That(Main.TabSwitcher.IsOpen.Value, Is.False);
        }

        // A tool tab comes to the front in its own window.
        TabSwitcherItem tool = switcher.Tools.Single(item => item.Title == Strings.DockLayout);
        switcher.Select(TabSwitcherGroup.Tools, switcher.Tools.IndexOf(tool));
        Assert.That(switcher.Commit()?.Tool, Is.SameAs(tool.Tool));
        Assert.That(windows.Second.ShownElsewhere, Is.Empty);

        // Another scene is for the window that shows it, or is to show it.
        Assert.That(switcher.Begin(TabSwitcherGroup.Documents, 1, KeyModifiers.None), Is.True);
        Assert.That(switcher.Commit()?.Document, Is.SameAs(mainTab));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(windows.Second.ShownElsewhere, Is.EqualTo(new CoreObject[] { main.Scene }));
            Assert.That(windows.Second.Commands.ShownTab.Value, Is.SameAs(secondTab));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(mainTab));
        }

        Assert.That(Main.TabSwitcher.Begin(TabSwitcherGroup.Tools, 1, KeyModifiers.None), Is.True);
        Assert.That(Main.TabSwitcher.Tools.Select(item => item.Tool), Is.EquivalentTo(ToolsOf(main)));

        static object[] ToolsOf(EditViewModel editor) =>
            [
                .. BeutlDockFactory
                    .Traverse(editor.DockHost.Layout.Value)
                    .Where(dockable => dockable is BeutlToolDockable or PlayerToolDockable)
                    .Distinct(),
            ];
    }

    // They find the commands of the window around them, and the view that those are attached to.
    [AvaloniaTest]
    public async Task The_views_of_the_palette_and_the_tab_switcher_work_without_MainView_around_them()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        TabSwitcherViewModel switcher = windows.Second.Commands.TabSwitcher;
        CommandPaletteViewModel palette = windows.Second.Commands.CommandPalette;
        var switcherView = new TabSwitcherView { DataContext = switcher };
        var paletteView = new CommandPaletteView { DataContext = palette };
        var button = new Button();
        var view = new Panel { DataContext = windows.Second, Children = { button, paletteView, switcherView } };
        // As MainView does.
        Main.ContextCommandManager.Attach(view, MainViewExtension.Instance);
        view.AddHandler(InputElement.KeyDownEvent, switcherView.HandleKeyDown, RoutingStrategies.Tunnel);
        view.AddHandler(
            InputElement.KeyUpEvent,
            switcherView.HandleKeyUp,
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        var window = new Window
        {
            Content = view,
            Width = 1000,
            Height = 700,
        };
        window.Show();
        HeadlessTestHelpers.Render(2);
        try
        {
            button.Focus();
            PressNextTab();
            Assert.That(switcher.IsOpen.Value, Is.True);
            TabSwitcherItem? first = switcher.SelectedItem;
            PressNextTab();
            Assert.That(
                switcher.SelectedItem,
                Is.Not.Null.And.Not.SameAs(first),
                "The same key goes on to the next tab."
            );
            window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.None, null);
            HeadlessTestHelpers.Settle();
            Assert.That(switcher.IsOpen.Value, Is.False);
            // There is no editor here to focus the tab in.
            Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(view));

            button.Focus();
            palette.Open();
            TextBox query = paletteView.FindControl<TextBox>("QueryTextBox")!;
            await HeadlessTestHelpers.WaitUntilAsync(() => query.IsFocused);
            PressNextTab();
            Assert.That(
                (query.IsFocused, switcher.IsOpen.Value),
                Is.EqualTo((true, false)),
                "The palette keeps its keys."
            );
            view.Children.Remove(button);
            palette.Close();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                ReferenceEquals(window.FocusManager!.GetFocusedElement(), view)
            );
        }
        finally
        {
            window.Close();
        }

        void PressNextTab()
        {
            window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
            HeadlessTestHelpers.Settle();
        }
    }

    // The user can turn to the main window, and show another scene there, while the picker is open.
    [AvaloniaTest]
    public async Task Import_Media_asks_on_its_window_and_adds_to_the_scene_there()
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        Scene first = EditorOf(Main).Scene;
        Scene second = EditorOf(windows.Second).Scene;
        Scene third = AddScene(windows.Project, "third");
        IStorageFile picture = PickedFile(CreatePicture(windows.Project));
        var picked = new TaskCompletionSource<IReadOnlyList<IStorageFile>>();
        windows
            .SecondStorage.Setup(storage => storage.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .Returns(picked.Task);

        Task import = RunAsync(Entry(windows.Second.Commands, Strings.File, Strings.ImportMedia));
        windows.MainWindow.Activate();
        TestShell.Editor.ActivateTabItem(third);
        picked.SetResult([picture]);
        await import;
        HeadlessTestHelpers.Settle();
        Assert.That((first.Children.Count, second.Children.Count, third.Children.Count), Is.EqualTo((0, 1, 0)));

        // The picker of the main window has not been asked for until now, as it was not set up.
        windows
            .MainStorage.Setup(storage => storage.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .ReturnsAsync([picture]);
        await RunAsync(Entry(Main.Commands, Strings.File, Strings.ImportMedia));
        HeadlessTestHelpers.Settle();
        Assert.That((first.Children.Count, second.Children.Count, third.Children.Count), Is.EqualTo((0, 1, 1)));
        windows.SecondStorage.Verify(
            storage => storage.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()),
            Times.Once
        );
    }

    // The editor of the scene lives on, but the window no longer shows it.
    [AvaloniaTest]
    public async Task Import_Media_gives_up_when_the_scene_of_its_window_has_changed([Values] bool second)
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        Scene third = AddScene(windows.Project, "third");
        Scene scene = EditorOf(windows.Second).Scene;
        var picked = new TaskCompletionSource<IReadOnlyList<IStorageFile>>();
        Mock<IStorageProvider> asked = second ? windows.SecondStorage : windows.MainStorage;
        asked.Setup(storage => storage.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>())).Returns(picked.Task);

        Task import = RunAsync(
            Entry(second ? windows.Second.Commands : Main.Commands, Strings.File, Strings.ImportMedia)
        );
        if (second)
            windows.Second.LetGo();
        TestShell.Editor.ActivateTabItem(second ? scene : third);
        picked.SetResult([PickedFile(CreatePicture(windows.Project))]);
        await import;
        HeadlessTestHelpers.Settle();

        Assert.That(
            windows.Project.Items.OfType<Scene>().Select(item => item.Children.Count),
            Is.EqualTo(new[] { 0, 0, 0 })
        );
    }

    [AvaloniaTest]
    public async Task Export_Subtitles_asks_on_its_window_and_writes_the_scene_there()
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        EditViewModel second = EditorOf(windows.Second);
        Scene third = AddScene(windows.Project, "third");
        await AddClipAsync(
            EditorOf(Main),
            () => new TextBlock { Text = { Value = "In the main window" } },
            select: true
        );
        await AddClipAsync(second, () => new TextBlock { Text = { Value = "In the second window" } }, select: true);
        string file = Path.Combine(TestShell.ProjectRoot(second), "exported.srt");
        windows
            .SecondStorage.Setup(storage => storage.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()))
            .ReturnsAsync(PickedFile(file));

        Task export = RunAsync(Entry(windows.Second.Commands, Strings.File, Strings.ExportSubtitlesMenu));
        ExportSubtitlesDialog dialog = await DialogOnAsync<ExportSubtitlesDialog>(windows.SecondWindow);
        Assert.That(DialogsOn(windows.MainWindow), Is.Empty);
        windows.MainWindow.Activate();
        TestShell.Editor.ActivateTabItem(third);
        Confirm(dialog);
        await export;

        Assert.That(File.ReadAllText(file), Does.Contain("In the second window").And.Not.Contain("In the main window"));
    }

    [AvaloniaTest]
    public async Task The_dialogs_of_the_Scene_menu_show_on_their_window_and_act_on_the_scene_there()
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        Scene main = EditorOf(Main).Scene;

        Task creation = RunAsync(Entry(windows.Second.Commands, Strings.Scene, Strings.CreateNewSceneMenu));
        CreateNewScene newScene = await DialogOnAsync<CreateNewScene>(windows.SecondWindow);
        Assert.That(DialogsOn(windows.MainWindow), Is.Empty);
        newScene.Hide();
        await creation;

        await RunAsync(Entry(windows.Second.Commands, Strings.Scene, Strings.RemoveFromProjectMenu));
        FAContentDialog confirmation = await DialogOnAsync<FAContentDialog>(windows.SecondWindow);
        Assert.That(DialogsOn(windows.MainWindow), Is.Empty);
        Confirm(confirmation);
        await HeadlessTestHelpers.WaitUntilAsync(() => windows.Project.Items.Count == 1);
        Assert.That(windows.Project.Items.Single(), Is.SameAs(main));
    }

    [AvaloniaTest]
    public async Task What_a_command_does_with_a_window_it_does_with_its_own()
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        MenuBarViewModel menuBar = windows.Second.Commands.MenuBar;

        menuBar.ToggleFullScreen.Execute();
        Main.MenuBar.ZoomWindow.Execute();
        Assert.That(
            (windows.MainWindow.WindowState, windows.SecondWindow.WindowState),
            Is.EqualTo((WindowState.Maximized, WindowState.FullScreen))
        );

        menuBar.ShowTutorials.Execute();
        TutorialListDialog tutorials = await DialogOnAsync<TutorialListDialog>(windows.SecondWindow);
        Assert.That(DialogsOn(windows.MainWindow), Is.Empty);
        tutorials.Hide();
        await HeadlessTestHelpers.WaitUntilAsync(() => DialogsOn(windows.SecondWindow).Length == 0);

        SettingsDialog settings = HeadlessAppWindow.Create(() =>
        {
            menuBar.ShowSettings.Execute();
            return SettingsDialog.Current!;
        });
        HeadlessTestHelpers.Settle();
        Assert.That(settings.Owner, Is.SameAs(windows.SecondWindow));
        settings.Close();
        HeadlessTestHelpers.Settle();
    }

    // Avalonia knows one focus for the whole app, whichever window it is asked for.
    [AvaloniaTest]
    public async Task A_version_control_flyout_opens_where_the_focus_is_in_its_window_or_at_its_content()
    {
        await using ShownWindows windows = await ShownWindows.CreateAsync();
        var inMainWindow = new Button();
        ((Grid)windows.MainView.Content!).Children.Add(inMainWindow);
        // A floating tool window has no commands of its own and hands its keys on.
        var inToolWindow = new Button();
        var toolWindow = new Window { Content = inToolWindow };
        toolWindow.Show();
        HeadlessTestHelpers.Render();
        try
        {
            Assert.That(AnchorWithFocusOn(windows.SecondButton), Is.SameAs(windows.SecondButton));
            Assert.That(AnchorWithFocusOn(inToolWindow), Is.SameAs(inToolWindow));
            Assert.That(AnchorWithFocusOn(inMainWindow), Is.SameAs(windows.SecondButton.Parent));
        }
        finally
        {
            toolWindow.Close();
        }

        Control AnchorWithFocusOn(Button button)
        {
            Assert.That(button.Focus(), Is.True);
            return windows.SecondHandlers.GetVersionControlFlyoutAnchor();
        }
    }

    // The services, the settings and the scene itself outlive a window that closes before its main window does.
    [AvaloniaTest]
    public async Task Nothing_that_outlives_a_window_keeps_its_disposed_commands_alive()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();

        (string Name, WeakReference Reference)[] parts = UseAndDispose(EditorOf(windows.Second));
        for (int i = 0; i < 50 && parts.Any(part => part.Reference.IsAlive); i++)
        {
            HeadlessTestHelpers.Settle();
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.That(parts.Where(part => part.Reference.IsAlive).Select(part => part.Name), Is.Empty);
    }

    // Not async, so that none of its locals stays in a state machine.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Name, WeakReference Reference)[] UseAndDispose(EditViewModel editor)
    {
        var window = new SceneWindow(Main, editor.Scene);
        WindowCommands commands = window.Commands;
        commands.MenuBar.SelectAll.Execute();
        using (TestShell.Editor.SuspendEditor(editor))
            HeadlessTestHelpers.Settle();
        // The window can close with these open.
        Assert.That(commands.TabSwitcher.Begin(TabSwitcherGroup.Tools, 1, KeyModifiers.None), Is.True);
        commands.CommandPalette.Open();
        HeadlessTestHelpers.Settle();
        window.Dispose();
        return
        [
            ("the window", new WeakReference(window)),
            ("its commands", new WeakReference(commands)),
            ("the menu bar", new WeakReference(commands.MenuBar)),
            ("the menu entries", new WeakReference(commands.MenuItems)),
            ("the command palette", new WeakReference(commands.CommandPalette)),
            ("the tab switcher", new WeakReference(commands.TabSwitcher)),
        ];
    }

    [AvaloniaTest]
    public async Task Disposed_commands_no_longer_follow_what_the_menus_list()
    {
        await using TwoWindows windows = await TwoWindows.CreateAsync();
        ViewConfig config = TestShell.Configuration.ViewConfig;
        WindowCommands commands = windows.Second.Commands;
        const int PackageId = -5306;
        IReadOnlyList<MainMenuItem>[] lists =
        [
            Entry(commands, Strings.File, Strings.RecentFiles).Items!,
            Entry(commands, Strings.File, Strings.RecentProjects).Items!,
            Entry(commands, Strings.View, Strings.Tools).Items!,
            Entry(commands, Strings.View, Strings.ApplyDockLayout).Items!,
        ];
        try
        {
            AddToEachList("before");
            Assert.That(lists.Select(Headers), Is.All.Contain("before"), "The lists are followed until then.");

            commands.Dispose();
            AddToEachList("after");
            Assert.That(lists.Select(Headers), Is.All.Not.Contain("after"));
        }
        finally
        {
            foreach (string name in new[] { "before", "after" })
            {
                config.RecentFiles.Remove(name);
                config.RecentProjects.Remove(name);
                foreach (
                    DockLayoutPresetItem preset in DockLayoutPresetService
                        .Instance.Items.Where(item => item.Name.Value == name)
                        .ToArray()
                )
                    DockLayoutPresetService.Instance.Remove(preset);
            }

            TestShell.Extensions.RemoveExtensions(PackageId);
            TestShell.Extensions.RemoveExtensions(PackageId - 1);
        }

        static string[] Headers(IReadOnlyList<MainMenuItem> list) => [.. list.Select(item => item.Header ?? "")];

        void AddToEachList(string name)
        {
            config.UpdateRecentFile(name);
            config.UpdateRecentProject(name);
            TestShell.Extensions.AddExtensions(
                name == "before" ? PackageId : PackageId - 1,
                [new ListedToolTabExtension(name)]
            );
            DockLayoutPresetService.Instance.Save(name, new JsonObject());
            HeadlessTestHelpers.Settle();
        }
    }

    // The settings hold them so, and a window made at the start finds those of the earlier runs there.
    [AvaloniaTest]
    public async Task Recent_files_and_projects_are_listed_newest_first_also_those_of_earlier_runs()
    {
        await TestReset.ResetShellAsync();
        ViewConfig config = TestShell.Configuration.ViewConfig;
        string[] oldFiles = [.. config.RecentFiles],
            oldProjects = [.. config.RecentProjects];
        config.RecentFiles.Replace(["newest", "middle", "oldest"]);
        config.RecentProjects.Replace(["newest", "middle", "oldest"]);
        var main = new MainViewModel(Main.AppServices, Main.SessionId);
        try
        {
            AssertListed("newest", "middle", "oldest");

            config.UpdateRecentFile("oldest");
            config.UpdateRecentProject("oldest");
            AssertListed("oldest", "newest", "middle");

            // A rename on disk replaces the entry where it is.
            config.RecentFiles[1] = "renamed";
            config.RecentProjects[1] = "renamed";
            AssertListed("oldest", "renamed", "middle");

            config.RecentFiles.Remove("renamed");
            config.RecentProjects.Remove("renamed");
            AssertListed("oldest", "middle");
        }
        finally
        {
            main.Dispose();
            await main.WaitForDisposalAsync();
            config.RecentFiles.Replace(oldFiles);
            config.RecentProjects.Replace(oldProjects);
        }

        void AssertListed(params string[] expected) =>
            Assert.Multiple(() =>
            {
                Assert.That(Listed(Strings.RecentFiles), Is.EqualTo(expected));
                Assert.That(Listed(Strings.RecentProjects), Is.EqualTo(expected));
            });

        string?[] Listed(string menu) =>
            [.. Entry(main.Commands, Strings.File, menu).Items!.Select(item => item.Header)];
    }

    [AvaloniaTest]
    public async Task A_closed_main_window_no_longer_follows_the_recent_files_and_projects()
    {
        await TestReset.ResetShellAsync();
        ViewConfig config = TestShell.Configuration.ViewConfig;
        var main = new MainViewModel(Main.AppServices, Main.SessionId);
        try
        {
            config.UpdateRecentFile("before");
            config.UpdateRecentProject("before");
            Assert.That(main.MenuBar.RecentFileItems, Does.Contain("before"));
            Assert.That(main.MenuBar.RecentProjectItems, Does.Contain("before"));

            main.Dispose();
            await main.WaitForDisposalAsync();
            config.UpdateRecentFile("after");
            config.UpdateRecentProject("after");
            Assert.That(main.MenuBar.RecentFileItems, Does.Not.Contain("after"));
            Assert.That(main.MenuBar.RecentProjectItems, Does.Not.Contain("after"));
        }
        finally
        {
            foreach (string name in new[] { "before", "after" })
            {
                config.RecentFiles.Remove(name);
                config.RecentProjects.Remove(name);
            }
        }
    }

    private static MainViewModel Main => TestShell.MainViewModel;

    private static (ICommandWindow First, ICommandWindow Second) InOrder(TwoWindows windows, bool secondFirst) =>
        secondFirst ? (windows.Second, Main) : (Main, windows.Second);

    private static EditViewModel EditorOf(ICommandWindow window) =>
        (EditViewModel)window.Commands.ShownTab.Value!.Context.Value;

    private static EditViewModel EditorOf(Scene scene) =>
        TestShell
            .Editor.TabItems.Select(tab => tab.Context.Value)
            .OfType<EditViewModel>()
            .Single(editor => editor.Scene == scene);

    private static IEditorSelection Selection(EditViewModel editor) => editor.GetRequiredService<IEditorSelection>();

    private static bool HasTool<TExtension>(EditViewModel editor)
        where TExtension : ToolTabExtension => editor.DockHost.FindToolContext(typeof(TExtension)) is not null;

    private static bool ShowsProjectAssets(EditViewModel editor) =>
        editor.FindToolTab<FileBrowserTabViewModel>(tab => tab.IsProjectAssetsView.Value) is not null;

    // What a command can change in an editor.
    private static string Describe(EditViewModel editor) =>
        string.Join(
            Environment.NewLine,
            $"{editor.Scene.Children.Count} clips, {Selection(editor).SelectedElements.Count} selected, {editor.Scene.Markers.Count} markers",
            $"{editor.HistoryManager.UndoCount} to undo, {editor.HistoryManager.RedoCount} to redo, unsaved: {editor.HasUnsavedSceneChanges}",
            $"assets: {ShowsProjectAssets(editor)}",
            string.Join(", ", editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext.Extension.Name))
        );

    private static Task Nothing(EditViewModel editor) => Task.CompletedTask;

    private static Task Mark(EditViewModel editor)
    {
        editor.ToggleMarkerAtCurrentTime();
        return Task.CompletedTask;
    }

    private static async Task MarkAndUndo(EditViewModel editor)
    {
        await Mark(editor);
        await editor.UndoAsync();
    }

    private static Task AddClip(EditViewModel editor) => AddClipAsync(editor, () => new RectShape(), select: false);

    private static Task AddSelectedClip(EditViewModel editor) =>
        AddClipAsync(editor, () => new RectShape(), select: true);

    private static async Task AddClipAsync(EditViewModel editor, Func<EngineObject> create, bool select)
    {
        await TestShell.AddElementAsync(editor, create, MediaTime.Zero, MediaTime.FromSeconds(1));
        Selection(editor).SelectedElements.Clear();
        if (select)
            Selection(editor).Select(editor.Scene.Children.Single());
        HeadlessTestHelpers.Settle();
    }

    // Leaves the scene empty, and a clip on the clipboard.
    private static async Task CutClip(EditViewModel editor)
    {
        await AddClip(editor);
        await editor.GetRequiredService<IElementClipboardService>().CutAsync(editor.Scene, [.. editor.Scene.Children]);
        HeadlessTestHelpers.Settle();
    }

    private static async Task AddClipAndCloseTimeline(EditViewModel editor)
    {
        await AddClip(editor);
        editor.CloseToolTab(editor.FindToolTab<TimelineTabViewModel>()!);
        Assert.That(editor.FindToolTab<TimelineTabViewModel>(), Is.Null);
    }

    private static Task OpenDockLayoutTab(EditViewModel editor)
    {
        Assert.That(editor.OpenToolTab(new DockLayoutViewModel(editor)), Is.True);
        return Task.CompletedTask;
    }

    private static MainMenuItem Entry(WindowCommands commands, params string[] headers)
    {
        IReadOnlyList<MainMenuItem> items = commands.MenuItems;
        foreach (string header in headers[..^1])
            items = items.Single(item => item.Header == header).Items!;
        return items.Single(item => item.Header == headers[^1]);
    }

    private static Task RunAsync(MainMenuItem entry)
    {
        HeadlessTestHelpers.Settle();
        Assert.That(entry.Command!.CanExecute(entry.CommandParameter), Is.True, entry.Header);
        return RunIfEnabledAsync(entry);
    }

    private static Task RunIfEnabledAsync(MainMenuItem entry)
    {
        if (entry.CommandParameter is null)
            return MenuBarViewModel.ExecuteCommandAsync(entry.Command!);

        if (entry.Command!.CanExecute(entry.CommandParameter))
            entry.Command.Execute(entry.CommandParameter);
        return Task.CompletedTask;
    }

    private static async Task RunFromPaletteAsync(WindowCommands commands, string id)
    {
        CommandPaletteViewModel palette = commands.CommandPalette;
        palette.Open();
        CommandPaletteItemViewModel item = palette.FilteredCommands.Single(item => item.Command.Id == id);
        Assert.That(item.IsEnabled, Is.True, id);
        palette.SelectedCommand.Value = item;
        await palette.ExecuteSelectedAsync();
    }

    private static FAContentDialog[] DialogsOn(Window window) =>
        [.. window.GetVisualDescendants().OfType<FAContentDialog>()];

    private static async Task<TDialog> DialogOnAsync<TDialog>(Window window)
        where TDialog : FAContentDialog
    {
        TDialog? dialog = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                dialog = DialogsOn(window).OfType<TDialog>().SingleOrDefault();
                return dialog is not null && !dialog.IsAnimating(Visual.OpacityProperty);
            },
            message: $"{typeof(TDialog).Name} did not open on the window."
        );
        return dialog!;
    }

    private static void Confirm(FAContentDialog dialog) =>
        HeadlessTestHelpers.Click(
            dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton")
        );

    private static string CreatePicture(Project project)
    {
        const string Png =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        string path = Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "picture.png");
        File.WriteAllBytes(path, Convert.FromBase64String(Png));
        return path;
    }

    private static IStorageFile PickedFile(string path)
    {
        var file = new Mock<IStorageFile>();
        file.SetupGet(item => item.Path).Returns(new Uri(path));
        return file.Object;
    }

    private static bool IsListedAsEnabled(ICommandWindow window, string id) =>
        window.Commands.CommandPalette.FilteredCommands.Single(item => item.Command.Id == id).IsEnabled;

    private static bool[] NeedAScene(ICommandWindow window)
    {
        MenuBarViewModel bar = window.Commands.MenuBar;
        ICommand[] commands =
        [
            bar.CloseFile,
            bar.RemoveFromProject,
            bar.RenameScene,
            bar.ImportMedia,
            bar.ExportSubtitles,
            bar.CutLayer,
            bar.CopyLayer,
            bar.PasteLayer,
            bar.DeleteLayer,
            bar.SelectAll,
            bar.ShowSceneSettings,
            bar.RelinkMedia,
            bar.ShowUndisplayableData,
            bar.ResetDockLayout,
            bar.ApplyDockLayout,
            bar.ApplyBuiltInDockLayout,
            bar.OpenDockLayoutTab,
            Entry(window.Commands, Strings.Scene, Strings.Markers, Strings.ToggleMarker).Command!,
            Entry(window.Commands, Strings.Scene, Strings.Playback, Strings.ToggleLoop).Command!,
        ];
        return [.. commands.Select(command => command.CanExecute(null))];
    }

    private static bool[] NeedAnEnabledEditor(ICommandWindow window) =>
        [
            ((ICommand)window.Commands.MenuBar.ExportSubtitles).CanExecute(null),
            Entry(window.Commands, Strings.Scene, Strings.Markers, Strings.ToggleMarker).Command!.CanExecute(null),
            Entry(window.Commands, Strings.Edit, Strings.Delete).EditActionAvailability!.Value.IsEnabled(),
            window.Commands.TabSwitcher.CanOpen,
        ];

    // Adds a scene to the project and opens its editor, while the main window goes on showing the scene it shows.
    private static Scene AddScene(Project project, string name)
    {
        string file = Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, name, name + ".scene");
        var scene = new Scene(640, 480, name) { Uri = new Uri(file) };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        using (TestShell.Editor.SuppressProjectItemActivation())
            ProjectPersistence.AddItemAndPersist(project, scene);
        Assert.That(TestShell.Editor.GetOrCreateBackgroundTabItem(scene), Is.Not.Null);
        HeadlessTestHelpers.Settle();
        return scene;
    }

    // A project with two scenes. The main window shows one of them, and the second window keeps to the other one.
    private sealed class TwoWindows : IAsyncDisposable
    {
        private readonly Window _clipboardOwner = new();
        private readonly bool _wasProjectListExpanded = TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value;

        private TwoWindows(Project project, SceneWindow second)
        {
            Project = project;
            Second = second;
            _clipboardOwner.Show();
            ClipboardHelper.OverrideClipboard = _clipboardOwner.Clipboard;
        }

        public Project Project { get; }

        public SceneWindow Second { get; }

        public static async Task<TwoWindows> CreateAsync()
        {
            (Project project, _, _) = await TestShell.OpenNewSceneAsync("window-commands");
            return new TwoWindows(project, new SceneWindow(Main, AddScene(project, "second")));
        }

        public async ValueTask DisposeAsync()
        {
            Second.Dispose();
            Main.CommandPalette.Close();
            Main.TabSwitcher.Close();
            ClipboardHelper.OverrideClipboard = null;
            _clipboardOwner.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
            // The Agent layout opens the project list too.
            TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value = _wasProjectListExpanded;
        }
    }

    // Stands for the view model of a window that shows one scene of its main window's project. It belongs to the file of the
    // scene, whose tab and editor can be replaced.
    private sealed class SceneWindow : ICommandWindow, IDisposable
    {
        private readonly EditorService _editors;
        private readonly string _file;
        private readonly ReactivePropertySlim<EditorTabItem?> _shownTab = new();

        public SceneWindow(MainViewModel main, Scene scene)
        {
            _editors = main.EditorService;
            _file = scene.Uri!.LocalPath;
            _editors.TabItems.CollectionChanged += OnTabsChanged;
            FindTab();
            Commands = new WindowCommands(this, main, _shownTab, ShownElsewhere.Add);
        }

        public WindowCommands Commands { get; }

        // What the commands asked to show, which a window that keeps to its scene leaves to another one.
        public List<CoreObject> ShownElsewhere { get; } = [];

        // As when the main window is to show the scene again.
        public void LetGo()
        {
            _editors.TabItems.CollectionChanged -= OnTabsChanged;
            _shownTab.Value = null;
        }

        private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => FindTab();

        private void FindTab() =>
            _shownTab.Value = _editors.TabItems.FirstOrDefault(tab => tab.FilePath.Value == _file);

        public void Dispose()
        {
            _editors.TabItems.CollectionChanged -= OnTabsChanged;
            Commands.Dispose();
        }
    }

    // The two windows on screen, each with the pickers of its own. The second one has what its commands do with a window, but
    // no MainView.
    private sealed class ShownWindows : IAsyncDisposable
    {
        private readonly TwoWindows _windows;

        private ShownWindows(TwoWindows windows)
        {
            _windows = windows;
            MainWindow = Show(Main, MainStorage.Object);
            MainView = new MainView();
            MainWindow.Content = MainView;
            SecondWindow = Show(Second, SecondStorage.Object);
            var content = new Border { Focusable = true, Child = SecondButton };
            SecondWindow.Content = content;
            SecondHandlers = new WindowCommandHandlers(
                content,
                Second.Commands,
                TestShell.Notifications,
                new ToolWindowLauncher()
            );
            HeadlessTestHelpers.Render();
        }

        public Project Project => _windows.Project;

        public SceneWindow Second => _windows.Second;

        public Window MainWindow { get; }

        public MainView MainView { get; }

        public Mock<IStorageProvider> MainStorage { get; } = new(MockBehavior.Strict);

        public Window SecondWindow { get; }

        public Button SecondButton { get; } = new();

        public WindowCommandHandlers SecondHandlers { get; }

        public Mock<IStorageProvider> SecondStorage { get; } = new(MockBehavior.Strict);

        public static async Task<ShownWindows> CreateAsync() => new(await TwoWindows.CreateAsync());

        // Shown before it gets its content, which skips what MainView does when the app starts.
        private static Window Show(ICommandWindow viewModel, IStorageProvider storage)
        {
            var window = new Window
            {
                DataContext = viewModel,
                Width = 1000,
                Height = 700,
            };
            TestStorageProviderFactory.SetProvider(window, storage);
            window.Show();
            return window;
        }

        public async ValueTask DisposeAsync()
        {
            SettingsDialog.Current?.Close();
            SecondHandlers.Dispose();
            SecondWindow.Close();
            MainWindow.DataContext = null;
            MainWindow.Close();
            await _windows.DisposeAsync();
        }
    }

    // A window whose content has the window's commands attached, as MainView has them.
    private sealed class KeyWindow : IDisposable
    {
        private readonly Border _view;
        private readonly Window _window;

        public KeyWindow(ICommandWindow viewModel)
        {
            _view = new Border { DataContext = viewModel };
            Main.ContextCommandManager.Attach(_view, MainViewExtension.Instance);
            _window = new Window { Content = _view };
            _window.Show();
            HeadlessTestHelpers.Render();
        }

        public void Press(string commandId)
        {
            KeyGesture gesture = GetCommandGestureExtension.GetKeyGesture(typeof(MainViewExtension), commandId)!;
            _window.Activate();
            Assert.That(_view.Focus(), Is.True);
            _window.KeyPress(gesture.Key, (RawInputModifiers)gesture.KeyModifiers, PhysicalKey.None, null);
            HeadlessTestHelpers.Settle();
        }

        public void Dispose() => _window.Close();
    }

    private sealed class ListedToolTabExtension(string header) : ToolTabExtension
    {
        public override string Name => header;

        public override string DisplayName => header;

        public override string? Header => header;

        public override bool CanMultiple => false;

        public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
        {
            control = null;
            return false;
        }

        public override bool TryCreateContext(
            IEditorContext editorContext,
            [NotNullWhen(true)] out IToolContext? context
        )
        {
            context = null;
            return false;
        }
    }
}
