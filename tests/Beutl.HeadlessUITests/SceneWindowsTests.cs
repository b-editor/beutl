using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dialogs;
using Beutl.Views.Export;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Beutl.HeadlessUITests;

// A scene in a window of its own (#5306), with the main windows made as App makes them.
[TestFixture, NonParallelizable]
public sealed class SceneWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_scene_opens_in_its_own_window_from_the_scene_list()
    {
        await using Setup setup = await Setup.StartAsync(3);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();

        Button button = await setup.OpenSceneListAsync(second);
        Assert.That(button.IsEffectivelyEnabled, Is.True);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();

        SceneWindow window = setup.WindowOf(second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsVisible, Is.True);
            Assert.That(window.View.EditorArea.DataContext, Is.SameAs(setup.EditorOf(second)));
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)), "The main window shows what it showed.");
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf(first)));
            Assert.That(IEditorWindowHost.Find(setup.EditorOf(second)), Is.SameAs(window));
            Assert.That(window.Owner, Is.Null, "It is independent on the desktop.");
        }
    }

    // The main window then shows the scene it showed before, and not merely another one it has.
    [AvaloniaTest]
    public async Task The_Scene_menu_opens_the_scene_on_screen_and_the_main_window_shows_the_one_before()
    {
        await using Setup setup = await Setup.StartAsync(4);
        Scene first = setup.Scenes[0], last = setup.Scenes[3];
        setup.Editors.ActivateTabItem(last);
        setup.Editors.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();

        await RunAsync(Entry(setup.Main.Commands, Strings.Scene, Strings.OpenInOwnWindow));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.WindowOf(first).View.EditorArea.DataContext, Is.SameAs(setup.EditorOf(first)));
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(last)));
        }
    }

    [AvaloniaTest]
    public async Task The_command_is_off_for_the_last_scene_of_the_main_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);

        HeadlessTestHelpers.Settle();
        Button button = await setup.OpenSceneListAsync(first);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Main.MenuBar.OpenSceneInWindow.CanExecute(), Is.False);
            Assert.That(button.IsEffectivelyEnabled, Is.False);
            Assert.That(IsListedAsEnabled(setup.Main, MainViewExtension.OpenSceneInWindowCommandId), Is.False);
            // The window of a scene keeps to it and has no such entry.
            Assert.That(setup.ViewModelOf(second).Commands.MenuBar.OpenSceneInWindow.CanExecute(), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Undo_and_save_act_on_the_scene_of_their_own_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        MenuBarViewModel own = setup.ViewModelOf(second).Commands.MenuBar;
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);

        await own.Undo.ExecuteAsync();
        Assert.That((first.Duration.Value, second.Duration.Value), Is.EqualTo((MediaTime.FromSeconds(7), MediaTime.FromSeconds(30))));
        await setup.Main.MenuBar.Undo.ExecuteAsync();
        Assert.That(first.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(30)));

        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        await own.Save.ExecuteAsync();
        HeadlessTestHelpers.Settle();
        string saved = string.Format(MessageStrings.ItemSaved, setup.TabOf(second).FileName.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((ReadDuration(first), ReadDuration(second)), Is.EqualTo((MediaTime.FromSeconds(30), MediaTime.FromSeconds(9))));
            Assert.That(MessagesIn(setup.WindowOf(second).View), Does.Contain(saved));
            Assert.That(MessagesIn(setup.MainView), Does.Not.Contain(saved));
        }
    }

    // Each has the export button of the main window, for its own scene (#6191).
    [AvaloniaTest]
    public async Task The_window_of_a_scene_exports_that_scene()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        ExportButton button = window.View.GetVisualDescendants().OfType<ExportButton>().Single();
        ExportPanelView panel = window.View.GetVisualDescendants().OfType<ExportPanelView>().Single();

        HeadlessTestHelpers.Click(button, move: true, ticks: 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.DataContext, Is.SameAs(setup.EditorOf(second).ExportPanel));
            Assert.That((setup.EditorOf(second).ExportPanel.IsOpen.Value, setup.EditorOf(first).ExportPanel.IsOpen.Value), Is.EqualTo((true, false)));
            Assert.That(setup.MainView.GetVisualDescendants().OfType<ExportPanelView>().Single().DataContext, Is.SameAs(setup.EditorOf(first).ExportPanel));
        }

        if (HeadlessCapture.IsRequested)
        {
            await Task.Delay(1000);
            HeadlessTestHelpers.Render(5);
            HeadlessCapture.SaveIfRequested(window, nameof(SceneWindowsTests), "export");
        }

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
        Assert.That(setup.EditorOf(second).ExportPanel.IsOpen.Value, Is.False);
    }

    // While the save waits for its turn the user goes to the main window, and shows another project there.
    [AvaloniaTest]
    public async Task A_save_that_waits_saves_the_scene_of_its_window([Values] bool switchProject)
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        string other = TwoMainWindows.WriteProject("other-project");

        Task save;
        using (await setup.Editors.WorkspaceFor(setup.Project).BeginProjectFileWriteAsync(CancellationToken.None))
        {
            save = setup.ViewModelOf(second).Commands.MenuBar.Save.ExecuteAsync();
            HeadlessTestHelpers.Settle();
            setup.Windows.GoTo(setup.Main);
            if (switchProject)
            {
                await TwoMainWindows.OpenProjectAsync(setup.Main, other);
                Assert.That(setup.WindowOf(second).IsVisible, Is.False, "It hides with its project.");
            }
        }

        await save.WaitAsync(s_timeout);
        Assert.That((ReadDuration(first), ReadDuration(second)), Is.EqualTo((MediaTime.FromSeconds(30), MediaTime.FromSeconds(9))));
    }

    // The dialogs and pickers of the commands used in the window show there and act on its scene. Removing the scene closes it.
    [AvaloniaTest]
    public async Task Import_Media_and_the_dialogs_of_the_Scene_menu_show_in_the_scene_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        setup.CreatingSceneWindow = window => TestStorageProviderFactory.SetProvider(window, storage.Object);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        WindowCommands commands = setup.ViewModelOf(second).Commands;
        string picture = CreatePicture(setup.Project);
        storage.Setup(provider => provider.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>())).ReturnsAsync([PickedFile(picture)]);

        await RunAsync(Entry(commands, Strings.File, Strings.ImportMedia));
        HeadlessTestHelpers.Settle();
        Assert.That((first.Children.Count, second.Children.Count), Is.EqualTo((0, 1)));

        Task creation = RunAsync(Entry(commands, Strings.Scene, Strings.CreateNewSceneMenu));
        CreateNewScene newScene = await DialogOnAsync<CreateNewScene>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        newScene.Hide();
        await creation;

        Task renaming = RunAsync(Entry(commands, Strings.Scene, Strings.RenameSceneMenu));
        FAContentDialog rename = await DialogOnAsync<FAContentDialog>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        rename.Hide();
        await renaming;
        await HeadlessTestHelpers.WaitUntilAsync(() => DialogsOn(window).Length == 0, s_timeout);

        // A scene with unsaved changes is not removed.
        await commands.MenuBar.Save.ExecuteAsync();
        Task removal = RunAsync(Entry(commands, Strings.Scene, Strings.RemoveFromProjectMenu));
        FAContentDialog confirmation = await DialogOnAsync<FAContentDialog>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        Confirm(confirmation);
        await removal;
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout, "The window of a removed scene stays.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Project.Items, Is.EqualTo(new[] { first }));
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
        }
    }

    // The main window always keeps a scene: when the last one of its own goes, the scene of the other window comes back.
    [AvaloniaTest]
    public async Task Removing_the_last_scene_of_the_main_window_gives_back_the_scene_of_its_own_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        SceneRemovalResult result = await setup.Editors.RemoveSceneFromProjectAsync(
            setup.Main.ProjectService, setup.Project, first, CancellationToken.None);
        Assert.That(result, Is.EqualTo(SceneRemovalResult.Removed));
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout, "The scene stays in its own window.");
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(second)));
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf(second)));
        }
    }

    // The keys of the window reach its commands, which act on its scene.
    [AvaloniaTest]
    public async Task Keys_in_the_scene_window_run_its_commands()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        WindowCommands commands = setup.ViewModelOf(second).Commands;
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        setup.Windows.GoTo(window);
        Assert.That(window.View.Focus(), Is.True);

        Press(window, "main.undo");
        // The undo goes on after the key.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => second.Duration.Value == MediaTime.FromSeconds(30), s_timeout, "The key did not undo in the scene window.");
        Assert.That(first.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

        Press(window, MainViewExtension.ShowCommandPaletteCommandId);
        Assert.That((commands.CommandPalette.IsOpen.Value, setup.Main.CommandPalette.IsOpen.Value), Is.EqualTo((true, false)));
        commands.CommandPalette.Close();
        HeadlessTestHelpers.Settle();
    }

    [AvaloniaTest]
    public async Task Picking_the_scene_in_the_list_or_with_the_tab_switcher_brings_its_window_to_the_front()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        setup.Windows.GoTo(setup.MainWindow);
        await setup.OpenSceneListAsync(second);
        ListBox list = setup.SceneList();
        list.SelectedItem = setup.TabOf(second);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsActive, Is.True, "The list did not bring the window to the front.");
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
            Assert.That(list.SelectedItem, Is.SameAs(setup.TabOf(first)), "The list marks the scene of the main window.");
        }

        setup.Windows.GoTo(setup.MainWindow);
        Assert.That(setup.MainView.Focus(), Is.True);
        TabSwitcherViewModel switcher = setup.Main.TabSwitcher;
        setup.MainWindow.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
        Assert.That(switcher.IsOpen.Value, Is.True);
        TabSwitcherItem picked = switcher.Documents.Single(item => item.Document == setup.TabOf(second));
        switcher.Select(TabSwitcherGroup.Documents, switcher.Documents.IndexOf(picked));
        setup.MainWindow.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsActive, Is.True, "The tab switcher did not bring the window to the front.");
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
            Assert.That(TopLevel.GetTopLevel(window.FocusManager?.GetFocusedElement() as Visual), Is.SameAs(window), "The focus stays behind.");
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_scene_window_gives_the_scene_back_with_its_history()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        EditViewModel editor = setup.EditorOf(second);
        setup.Detach(second);
        Edit(editor, 9);

        setup.WindowOf(second).Close();
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(second)));
            Assert.That(setup.EditorOf(second), Is.SameAs(editor), "The scene stays open.");
            Assert.That(editor.HistoryManager.CanUndo, Is.True);
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(editor));
            Assert.That(IEditorWindowHost.Find(editor), Is.SameAs(setup.MainWindow));
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_main_window_closes_its_scene_windows()
    {
        await using Setup setup = await Setup.StartAsync(2, windows: 2);
        Scene second = setup.Scenes[1];
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        await setup.Windows.CloseAsync(setup.Main);
        setup.Windows.Forget(setup.Main);

        Assert.That(window.IsVisible, Is.False);
        Assert.That(window.PlatformImpl, Is.Null, "It has closed, and not only hidden.");
    }

    [AvaloniaTest]
    public async Task Switching_projects_hides_the_scene_window_and_brings_it_back()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        EditViewModel editor = setup.EditorOf(second);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        string otherProject = TwoMainWindows.WriteProject("other-project");
        bool? shown = null;
        using IDisposable following = setup.Editors.IsSelectedEditor(editor).Subscribe(value => shown = value);

        await TwoMainWindows.OpenProjectAsync(setup.Main, otherProject);
        Assert.That((window.IsVisible, shown), Is.EqualTo((false, (bool?)false)));

        await TwoMainWindows.OpenProjectAsync(setup.Main, setup.ProjectFile);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((window.IsVisible, shown), Is.EqualTo((true, (bool?)true)));
            Assert.That(window.View.EditorArea.DataContext, Is.SameAs(editor));
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
        }
    }

    // A version-control operation closes the project and opens it again in one transition, as a rename does. The window waits
    // for the editor of the new model.
    [AvaloniaTest]
    public async Task The_window_waits_for_the_new_editor_when_its_project_is_opened_again([Values] bool rename)
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        EditViewModel old = setup.EditorOf(second);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        if (rename)
        {
            setup.Main.SceneDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("renamed");
            await setup.Main.RenameSceneTabAsync(setup.TabOf(second)).WaitAsync(s_timeout);
        }
        else
        {
            await using ProjectService.ProjectTransitionScope transition
                = await setup.Main.ProjectService.BeginRenameTransitionAsync(this);
            await transition.HoldOpeningsAsync();
            Assert.That(transition.TryKeepFile(setup.ProjectFile), Is.True);
            ProjectSession session = setup.Main.ProjectService.Sessions.Find(setup.ProjectFile)!;
            await transition.CloseSessionAsync(session, ProjectService.ProjectCloseIntent.SaveChanges);
            HeadlessTestHelpers.Settle();
            Assert.That(window.IsVisible, Is.True, "It closed while the project was closed.");
            await transition.OpenProjectAsync(setup.ProjectFile);
        }

        HeadlessTestHelpers.Settle();
        SceneInItsOwnWindow scene = setup.Editors.DetachedScenes.Single();
        var editor = (EditViewModel)scene.Tab.Value!.Context.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsVisible, Is.True);
            Assert.That(scene.Window, Is.SameAs(window));
            Assert.That(editor, Is.Not.SameAs(old));
            Assert.That(Path.GetFileNameWithoutExtension(editor.Scene.Uri!.LocalPath), Is.EqualTo(rename ? "renamed" : "second"));
            Assert.That(window.View.EditorArea.DataContext, Is.SameAs(editor));
            Assert.That(setup.Editors.SelectedTabItem.Value?.Context.Value.Object, Is.Not.SameAs(editor.Scene));
            Assert.That(IEditorWindowHost.Find(editor), Is.SameAs(window));
        }
    }

    [AvaloniaTest]
    public async Task What_the_editor_shows_goes_to_the_scene_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        EditViewModel editor = setup.EditorOf(second);
        setup.Editors.ActivateTabItem(second);
        HeadlessTestHelpers.Settle();
        BeutlDockFactory factory = editor.DockHost.Factory;
        BeutlToolDockable tool = factory.EnumerateTools().First();
        factory.FloatDockable(tool);
        HeadlessTestHelpers.Settle();
        var floating = (Window)factory.FindRoot(tool, _ => true)!.Window!.Host!;
        Assert.That(floating.Owner, Is.SameAs(setup.MainWindow));

        await RunAsync(Entry(setup.Main.Commands, Strings.Scene, Strings.OpenInOwnWindow));
        SceneWindow window = setup.WindowOf(second);
        HeadlessTestHelpers.Settle();
        Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));

        editor.GetRequiredService<INotificationService>().ShowInformation("In the scene window", "message");
        Task<FAContentDialogResult> asked = new FAContentDialog { Title = "Asked", CloseButtonText = "Close" }.ShowForEditorAsync(editor);
        FAContentDialog dialog = await DialogOnAsync<FAContentDialog>(window);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
            Assert.That(NotificationsIn(window.View), Does.Contain("In the scene window"));
            Assert.That(NotificationsIn(setup.MainView), Does.Not.Contain("In the scene window"));
            Assert.That((floating.Owner, floating.IsVisible), Is.EqualTo(((WindowBase?)window, true)), "The floating tool window stays behind.");
        }

        dialog.Hide();
        await asked.WaitAsync(s_timeout);
        // Dock can give a tool floated next the first floating window as its owner.
        BeutlToolDockable another = factory.EnumerateTools().First(other => other != tool);
        factory.FloatDockable(another);
        HeadlessTestHelpers.Settle();
        var floatedThere = (Window)factory.FindRoot(another, _ => true)!.Window!.Host!;
        Assert.That(floatedThere.IsVisible, Is.True);

        window.Close();
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((floating.Owner, floating.IsVisible), Is.EqualTo(((WindowBase?)setup.MainWindow, true)));
            Assert.That(floatedThere.IsVisible, Is.True, "A floating tool window was left hidden.");
        }

        ((IHostWindow)floatedThere).Exit();
        ((IHostWindow)floating).Exit();
        HeadlessTestHelpers.Settle();
    }

    // A scene the main window showed before it went to a window of its own: the first tool floated there belongs to that window.
    [AvaloniaTest]
    public async Task A_tool_floated_in_the_scene_window_belongs_to_it()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(second);
        HeadlessTestHelpers.Settle();
        setup.Editors.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        BeutlDockFactory factory = setup.EditorOf(second).DockHost.Factory;
        BeutlToolDockable tool = factory.EnumerateTools().First();

        factory.FloatDockable(tool);
        HeadlessTestHelpers.Settle();

        var floating = (Window)factory.FindRoot(tool, _ => true)!.Window!.Host!;
        Assert.That((floating.Owner, floating.IsVisible), Is.EqualTo(((WindowBase?)window, true)));
        ((IHostWindow)floating).Exit();
        HeadlessTestHelpers.Settle();
    }

    // A dock layout applied in the window of a scene leaves the project list of the main window as it is. That window has no
    // list beside its editor, so the agent layout halves it between the agent and the preview.
    [AvaloniaTest]
    public async Task A_layout_in_the_scene_window_leaves_the_project_list_alone()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(setup.Scenes[0]);
        setup.Detach(second);
        setup.Main.ProjectList.IsExpanded.Value = false;
        BuiltInDockLayout withList = BuiltInDockLayouts.All.First(BuiltInDockLayouts.ShowsProjectList);

        setup.ViewModelOf(second).Commands.MenuBar.ApplyBuiltInDockLayout.Execute(
            new BuiltInDockLayoutItem(withList, BuiltInDockLayouts.GetDisplayName(withList)));
        HeadlessTestHelpers.Settle();

        Assert.That(setup.Main.ProjectList.IsExpanded.Value, Is.False);
        Assert.That(setup.EditorOf(second).DockHost.CaptureLayout().ContainsKey(DockLayoutProjectList.Key), Is.False);
        Assert.That(withList, Is.EqualTo(BuiltInDockLayout.Agent));
        Assert.That(setup.EditorOf(second).DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!.Proportion, Is.EqualTo(0.5));
    }

    [AvaloniaTest]
    public async Task One_player_plays_at_a_time_between_the_main_window_and_the_scene_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        PlayerViewModel playing = setup.EditorOf(first).Player, starting = setup.EditorOf(second).Player;
        var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PlaybackOf(playing) = playback.Task;
        playing.IsPlaying.Value = true;

        starting.ShuttleForward();
        await HeadlessTestHelpers.WaitUntilAsync(() => !playing.IsPlaying.Value, s_timeout, "The main window plays on.");

        playback.TrySetResult();
        await playing.Pause().WaitAsync(s_timeout);
        await starting.Pause().WaitAsync(s_timeout);
    }

    private static void Press(Window window, string id)
    {
        KeyGesture gesture = GetCommandGestureExtension.GetKeyGesture(typeof(MainViewExtension), id)!;
        window.KeyPress(gesture.Key, (RawInputModifiers)gesture.KeyModifiers, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
    }

    private static void Edit(EditViewModel editor, int seconds)
    {
        editor.Scene.Duration.Value = MediaTime.FromSeconds(seconds);
        editor.HistoryManager.Commit();
    }

    private static MediaTime ReadDuration(Scene scene) => TwoMainWindows.ReadDuration(scene);

    private static string?[] NotificationsIn(INotificationHost view)
        => [.. view.NotificationPanel.Children.Concat(view.HiddenNotificationPanel.Children).OfType<FAInfoBar>().Select(static bar => bar.Title)];

    private static string?[] MessagesIn(INotificationHost view)
        => [.. view.NotificationPanel.Children.Concat(view.HiddenNotificationPanel.Children).OfType<FAInfoBar>().Select(static bar => bar.Message)];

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
        return MenuBarViewModel.ExecuteCommandAsync(entry.Command!);
    }

    private static bool IsListedAsEnabled(ICommandWindow window, string id)
    {
        window.Commands.CommandPalette.Open();
        try
        {
            return window.Commands.CommandPalette.FilteredCommands.Single(item => item.Command.Id == id).IsEnabled;
        }
        finally
        {
            window.Commands.CommandPalette.Close();
        }
    }

    private static FAContentDialog[] DialogsOn(Window window) => [.. window.GetVisualDescendants().OfType<FAContentDialog>()];

    private static async Task<TDialog> DialogOnAsync<TDialog>(Window window)
        where TDialog : FAContentDialog
    {
        TDialog? dialog = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            dialog = DialogsOn(window).OfType<TDialog>().SingleOrDefault();
            return dialog is not null && !dialog.IsAnimating(Visual.OpacityProperty);
        }, s_timeout, $"{typeof(TDialog).Name} did not open on the window.");
        return dialog!;
    }

    private static void Confirm(FAContentDialog dialog)
        => HeadlessTestHelpers.Click(dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton"));

    private static string CreatePicture(Project project)
    {
        const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackTask")]
    private static extern ref Task PlaybackOf(PlayerViewModel player);

    // A main window as App makes it, with a project of several scenes open in it.
    private sealed class Setup : IAsyncDisposable
    {
        private Setup(ShownMainWindows windows, string projectFile)
        {
            Windows = windows;
            ProjectFile = projectFile;
        }

        public ShownMainWindows Windows { get; }

        public MainViewModel Main => Windows[0];

        public Window MainWindow => Windows.WindowOf(Main);

        public MainView MainView => MainWindows.FindMainView(MainWindow)!;

        public EditorService Editors => Main.EditorService;

        public string ProjectFile { get; }

        public Project Project => Main.ProjectService.CurrentProject.Value!;

        public Scene[] Scenes => [.. Project.Items.OfType<Scene>()];

        // Called with each window of a scene once it is made.
        public Action<SceneWindow>? CreatingSceneWindow
        {
            get => Windows.SceneWindowCreated;
            set => Windows.SceneWindowCreated = value;
        }

        public static async Task<Setup> StartAsync(int scenes, int windows = 1)
        {
            ShownMainWindows shown = await ShownMainWindows.StartAsync(windows, withViews: true, withKeys: true);
            string file = WriteProject(scenes);
            await TwoMainWindows.OpenProjectAsync(shown[0], file);
            return new Setup(shown, file);
        }

        // Scenes named first, second, third and so on.
        private static string WriteProject(int count)
        {
            string folder = Path.Combine(TestShell.NewWorkspace($"scene-windows-{Guid.NewGuid():N}"), "scene-windows");
            string[] names = ["first", "second", "third", "fourth"];
            var project = new Project { Uri = UriHelper.CreateFromPath(Path.Combine(folder, "scene-windows.bep")) };
            foreach (string name in names[..count])
            {
                var scene = new Scene(64, 64, name)
                {
                    Uri = UriHelper.CreateFromPath(Path.Combine(folder, name, $"{name}.scene")),
                    Duration = { Value = MediaTime.FromSeconds(30) },
                };
                CoreSerializer.StoreToUri(scene, scene.Uri);
                project.Items.Add(scene);
            }

            CoreSerializer.StoreToUri(project, project.Uri);
            return project.Uri.LocalPath;
        }

        public EditorTabItem TabOf(Scene scene) => Editors.TabItems.Single(tab => tab.Context.Value?.Object == scene);

        public EditViewModel EditorOf(Scene scene) => (EditViewModel)TabOf(scene).Context.Value;

        public SceneInItsOwnWindow Detach(Scene scene)
        {
            SceneInItsOwnWindow detached = Editors.Detach(TabOf(scene))!;
            Assert.That(detached, Is.Not.Null);
            HeadlessTestHelpers.Settle();
            return detached;
        }

        public SceneWindow WindowOf(Scene scene)
            => (SceneWindow)Editors.DetachedScenes.Single(detached => detached.Tab.Value?.Context.Value?.Object == scene).Window!;

        public SceneWindowViewModel ViewModelOf(Scene scene) => (SceneWindowViewModel)WindowOf(scene).DataContext!;

        // Opens the scene list of the title bar, and returns the button of scene's row that opens it in its own window.
        public async Task<Button> OpenSceneListAsync(Scene scene)
        {
            TitleBreadcrumbBar bar = MainView.TitleBreadcrumbBar;
            Button fileButton = bar.FindControl<Button>("FileButton")!;
            if (fileButton.Flyout is { IsOpen: false } flyout)
                flyout.ShowAt(fileButton);

            EditorTabItem tab = TabOf(scene);
            Button? button = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                button = MainWindow.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(item => item.Name == "OpenInOwnWindowButton" && ReferenceEquals(item.DataContext, tab));
                return button is not null;
            }, s_timeout, "The scene list has no row for the scene.");
            return button!;
        }

        public ListBox SceneList()
            => MainWindow.GetVisualDescendants().OfType<ListBox>().Single(list => ReferenceEquals(list.ItemsSource, Editors.TabItems));

        public ValueTask DisposeAsync() => Windows.DisposeAsync();
    }
}
