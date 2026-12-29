using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dialogs;
using Dock.Model.Controls;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Guards #2857: every New Scene entry point runs MenuBar.NewScene, and only while a project is open. The dialog itself
// cannot open in the headless host, because FAContentDialog.ShowAsync() needs an application lifetime to find its window.
[TestFixture]
public class NewSceneEntryPointTests
{
    [AvaloniaTest]
    public async Task Ctrl_N_and_the_command_palette_run_the_new_scene_command()
    {
        await TestReset.ResetShellAsync();
        await TestShell.CreateProjectAsync("new-scene-gesture");
        MenuBarViewModel menuBar = TestShell.MainViewModel.MenuBar;
        int runs = 0;
        using IDisposable counter = menuBar.NewScene.Subscribe(() =>
        {
            runs++;
            return Task.CompletedTask;
        });

        try
        {
            // Ctrl+N (Cmd+N on macOS) and the palette's "Create new scene" entry run this context command
            await MainViewExtension.Instance.RunAsync(TestShell.MainViewModel, new ContextCommandExecution("main.createNewFile"));

            Assert.Multiple(() =>
            {
                Assert.That(runs, Is.EqualTo(1));
                // The context command already lists "Create new scene" with its shortcut
                Assert.That(
                    menuBar.EnumeratePaletteCommands().Select(command => command.Command),
                    Has.None.SameAs(menuBar.NewScene));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Without_a_project_no_entry_point_runs_the_new_scene_command()
    {
        await TestReset.ResetShellAsync();
        MainViewModel mainViewModel = TestShell.MainViewModel;
        MenuBarViewModel menuBar = mainViewModel.MenuBar;
        var window = new Window { Width = 1280, Height = 720 };
        // Open the test host before attaching MainView, so it doesn't run the real App startup.
        window.Show();
        var view = new MainView { DataContext = mainViewModel };
        var macWindow = new MacWindow { DataContext = mainViewModel };
        try
        {
            window.Content = view;
            HeadlessTestHelpers.Render();
            int runs = 0;
            using IDisposable counter = menuBar.NewScene.Subscribe(() =>
            {
                runs++;
                return Task.CompletedTask;
            });

            await MainViewExtension.Instance.RunAsync(mainViewModel, new ContextCommandExecution("main.createNewFile"));

            MenuItem fileNewScene = view.GetLogicalDescendants().OfType<MenuItem>()
                .Single(item => Equals(item.Header, Strings.CreateSceneMenu));
            NativeMenu macFileMenu = FindMenuItem(NativeMenu.GetMenu(macWindow)!, Strings.File).Menu!;
            NativeMenu macNewMenu = FindMenuItem(macFileMenu, Strings.CreateNew).Menu!;
            NativeMenuItem macNewScene = FindMenuItem(macNewMenu, Strings.CreateSceneMenu);
            TitleBreadcrumbBar breadcrumb = view.GetVisualDescendants().OfType<TitleBreadcrumbBar>().Single();
            var fileFlyout = (Flyout)breadcrumb.FindControl<Button>("FileButton")!.Flyout!;
            fileFlyout.ShowAt(breadcrumb);
            HeadlessTestHelpers.Render();
            Button breadcrumbNewScene = ((Control)fileFlyout.Content!).GetVisualDescendants().OfType<Button>()
                .Concat(((Control)fileFlyout.Content!).GetLogicalDescendants().OfType<Button>())
                .First(button => Equals(button.Tag, "NewScene"));

            Assert.Multiple(() =>
            {
                Assert.That(runs, Is.Zero, "Ctrl+N and the command palette");
                Assert.That(((ICommand)menuBar.NewScene).CanExecute(null), Is.False);
                Assert.That(fileNewScene.Command, Is.SameAs(menuBar.NewScene), "File > New > Scene follows the command");
                Assert.That(macNewScene.Command, Is.SameAs(menuBar.NewScene), "macOS File > New > Scene follows the command");
                Assert.That(breadcrumbNewScene.IsEnabled, Is.False, "Title bar");
            });
            fileFlyout.Hide();
        }
        finally
        {
            macWindow.DataContext = null;
            macWindow.Close();
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_dialog_cannot_be_built_without_a_project()
    {
        await TestReset.ResetShellAsync();

        Assert.Throws<InvalidOperationException>(
            () => new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor));
    }

    // #6170: the folder of the open project can be on a network drive that does not answer.
    [AvaloniaTest]
    public async Task The_dialog_opens_before_the_disk_answers_and_then_takes_the_first_free_name()
    {
        await TestReset.ResetShellAsync();
        Project project = await TestShell.CreateProjectAsync("new-scene-held-disk");
        string folder = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Directory.CreateDirectory(Path.Combine(folder, "Scene1"));
        using var disk = new HeldDisk();
        // The control behind the dialog holds the focus as the editor would when the dialog is asked for.
        var behind = new Button();
        var window = new Window { Width = 800, Height = 720, Content = behind };
        window.Show();
        behind.Focus();
        var viewModel = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor, current: null, disk.Exists);
        var dialog = new CreateNewScene { DataContext = viewModel };
        Task<FAContentDialogResult>? closed = null;
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Location.Value, Is.EqualTo(folder));
                Assert.That(viewModel.Name.Value, Is.EqualTo("Scene1"));
                Assert.That(viewModel.CanCreate.Value, Is.False);
            });

            closed = dialog.ShowAsync(window);
            await SettleDialogAsync();
            // The keys reach the dialog, not the window behind, and Enter leaves it open.
            Assert.That(dialog.IsKeyboardFocusWithin, Is.True);
            PressKey(window, PhysicalKey.Enter);
            await SettleDialogAsync();
            Assert.Multiple(() =>
            {
                Assert.That(closed.IsCompleted, Is.False);
                Assert.That(project.Items.OfType<Scene>().Count(), Is.EqualTo(1));
            });

            disk.Release();
            await viewModel.Checking.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Name.Value, Is.EqualTo("Scene2"));
                Assert.That(viewModel.CanCreate.Value, Is.True);
                Assert.That((window.FocusManager!.GetFocusedElement() as Control)?.Name, Is.EqualTo("PrimaryButton"));
                Assert.That(disk.Asked.Where(question => question.OnUIThread), Is.Empty);
            });

            PressKey(window, PhysicalKey.Enter);
            await closed.WaitAsync(TestLimits.Hang);
            // One scene, though the dialog also saw the Enter that was pressed while the disk was asked.
            Assert.That(project.Items.OfType<Scene>().Select(scene => scene.Name.Value),
                Is.EqualTo(new[] { "new-scene-held-disk", "Scene2" }));
        }
        finally
        {
            disk.Release();
            if (closed is { IsCompleted: false })
            {
                dialog.Hide();
                await closed;
            }

            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // #6170: a click on a label moves the focus nowhere, before the disk answers as after it.
    [AvaloniaTest]
    public async Task A_click_on_a_label_leaves_the_focus_where_it_is_while_the_disk_is_asked()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-label");

        // Before the user moves the focus, the click leaves the keys in the dialog.
        await scene.ClickLabelAsync(Strings.Name);
        Assert.That(scene.Dialog.IsKeyboardFocusWithin, Is.True);

        // Once the user is in the name box, the click leaves the focus there and the typing goes on.
        await scene.ClickNameBoxAsync();
        PressKey(scene.Window, PhysicalKey.End);
        await scene.ClickLabelAsync(Strings.Name);
        scene.Window.KeyTextInput("x");

        Assert.Multiple(() =>
        {
            Assert.That(scene.Focused, Is.SameAs(scene.NameBox));
            Assert.That(scene.ViewModel.Name.Value, Is.EqualTo("Scene1x"));
        });
    }

    [AvaloniaTest]
    public async Task A_click_on_a_label_after_the_answer_leaves_the_typing_in_the_name_box()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-label-after");
        await scene.AnswerAsync();

        await scene.ClickNameBoxAsync();
        PressKey(scene.Window, PhysicalKey.End);
        await scene.ClickLabelAsync(Strings.Name);
        scene.Window.KeyTextInput("x");

        Assert.Multiple(() =>
        {
            Assert.That(scene.Focused, Is.SameAs(scene.NameBox));
            Assert.That(scene.ViewModel.Name.Value, Is.EqualTo("Scene1x"));
        });
    }

    // Tab and Shift+Tab keep the keys in the dialog while the disk is asked, so Enter presses nothing behind it.
    [AvaloniaTest]
    [TestCase(RawInputModifiers.None)]
    [TestCase(RawInputModifiers.Shift)]
    public async Task Tab_keeps_the_keys_in_the_dialog_while_the_disk_is_asked(RawInputModifiers modifiers)
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-tab");
        int behindClicks = 0;
        scene.Behind.Click += (_, _) => behindClicks++;

        PressKey(scene.Window, PhysicalKey.Tab, modifiers);
        bool keptInTheDialog = scene.Dialog.IsKeyboardFocusWithin;
        PressKey(scene.Window, PhysicalKey.Enter);

        Assert.Multiple(() =>
        {
            Assert.That(keptInTheDialog, Is.True);
            Assert.That(behindClicks, Is.Zero);
        });
    }

    // #6170: the free name can come after the user tabbed into the name box, which selects the name.
    [AvaloniaTest]
    public async Task A_name_selected_as_a_whole_stays_selected_when_the_free_one_replaces_it()
    {
        // The free name, Scene10, is longer than the proposed one.
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync(
            "new-scene-selected", [.. Enumerable.Range(1, 9).Select(number => $"Scene{number}")]);
        PressKey(scene.Window, PhysicalKey.Tab);
        Assert.That(scene.NameBox.SelectedText, Is.EqualTo("Scene1"));

        await scene.AnswerAsync();

        Assert.Multiple(() =>
        {
            Assert.That(scene.NameBox.SelectedText, Is.EqualTo("Scene10"));
            Assert.That(scene.Focused, Is.SameAs(scene.NameBox));
        });
        scene.Window.KeyTextInput("mine");
        Assert.That(scene.ViewModel.Name.Value, Is.EqualTo("mine"));
    }

    // Another window takes the keys and gives them back to what had them, which must still be able to take them.
    [AvaloniaTest]
    public async Task The_keys_come_back_to_the_dialog_after_another_window_while_the_disk_is_asked()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-other-window");
        var field = new TextBox();
        var other = new Window { Width = 300, Height = 200, Content = field };
        try
        {
            other.Show();
            HeadlessTestHelpers.Settle();
            field.Focus();
            Assert.That(scene.Dialog.IsKeyboardFocusWithin, Is.False);

            scene.Window.Activate();
            HeadlessTestHelpers.Settle();

            Assert.That(scene.Dialog.IsKeyboardFocusWithin, Is.True);
            PressKey(scene.Window, PhysicalKey.Escape);
            await scene.Closed.WaitAsync(TestLimits.Hang);
        }
        finally
        {
            other.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_menus_run_the_new_scene_command()
    {
        await TestReset.ResetShellAsync();
        await TestShell.CreateProjectAsync("new-scene-menus");
        MainViewModel mainViewModel = TestShell.MainViewModel;
        MenuBarViewModel menuBar = mainViewModel.MenuBar;
        var window = new Window { Width = 1280, Height = 720 };
        // Open the test host before attaching MainView, so it doesn't run the real App startup.
        window.Show();
        var view = new MainView { DataContext = mainViewModel };
        var macWindow = new MacWindow { DataContext = mainViewModel };
        try
        {
            window.Content = view;
            HeadlessTestHelpers.Render();

            MenuItem fileNewScene = view.GetLogicalDescendants().OfType<MenuItem>()
                .Single(item => Equals(item.Header, Strings.CreateSceneMenu));
            NativeMenu macFileMenu = FindMenuItem(NativeMenu.GetMenu(macWindow)!, Strings.File).Menu!;
            NativeMenu macNewMenu = FindMenuItem(macFileMenu, Strings.CreateNew).Menu!;
            NativeMenuItem macNewScene = FindMenuItem(macNewMenu, Strings.CreateSceneMenu);

            Assert.Multiple(() =>
            {
                Assert.That(fileNewScene.Command, Is.SameAs(menuBar.NewScene), "File > New > Scene");
                Assert.That(macNewScene.Command, Is.SameAs(menuBar.NewScene), "macOS File > New > Scene");
                Assert.That(((ICommand)menuBar.NewScene).CanExecute(null), Is.True, "A project is open.");
            });
        }
        finally
        {
            macWindow.DataContext = null;
            macWindow.Close();
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task New_scene_dialog_persists_frame_rate_sample_rate_and_channel_layout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            Project project = await TestShell.CreateProjectAsync("new-scene-rates");
            var vm = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor);
            vm.Name.Value = "CustomRates";
            vm.FrameRate.Value = "29.97";
            vm.SampleRate.Value = 48000;
            vm.ChannelLayout.Value = SpeakerLayout.Surround51;
            await vm.Checking;
            HeadlessTestHelpers.Settle();
            Assert.That(vm.CanCreate.Value, Is.True);

            await vm.Create.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            Scene created = project.Items.OfType<Scene>().Single(s => s.Name.Value == "CustomRates");
            System.Text.Json.Nodes.JsonNode file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(created.Uri!.LocalPath))!;
            Assert.Multiple(() =>
            {
                Assert.That(created.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
                Assert.That((string?)file["FrameRate"], Is.EqualTo("30000/1001"));
                Assert.That(created.SampleRate.Value, Is.EqualTo(48000));
                Assert.That((int?)file["SampleRate"], Is.EqualTo(48000));
                Assert.That(created.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
                Assert.That((int?)file["ChannelLayout"], Is.EqualTo((int)SpeakerLayout.Surround51));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_dialog_starts_with_the_settings_of_the_scene_that_is_open()
    {
        (Project project, Scene open, _) = await TestShell.OpenNewSceneAsync("new-scene-like-the-open-one", 1080, 1920, sampleRate: 48000);
        try
        {
            open.FrameRate.Value = new Rational(30000, 1001);
            open.ChannelLayout.Value = SpeakerLayout.Surround51;
            static (PixelSize, string, int, SpeakerLayout) Shown(CreateNewSceneViewModel dialog)
                => (dialog.Size.Value, dialog.FrameRate.Value, dialog.SampleRate.Value, dialog.ChannelLayout.Value);
            static (int, int, Rational, int, SpeakerLayout) Settings(Scene scene)
                => (scene.FrameSize.Value.Width, scene.FrameSize.Value.Height, scene.FrameRate.Value, scene.SampleRate.Value, scene.ChannelLayout.Value);

            var dialog = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor, open);
            Assert.Multiple(() =>
            {
                Assert.That(Shown(dialog), Is.EqualTo((new PixelSize(1080, 1920), "29.97", 48000, SpeakerLayout.Surround51)));
                Assert.That(Shown(new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor)),
                    Is.EqualTo((new PixelSize(1920, 1080), "30", 44100, SpeakerLayout.Stereo)), "Without an open scene");
            });

            await dialog.Checking;
            await dialog.Create.ExecuteAsync();
            HeadlessTestHelpers.Settle();
            Scene created = project.Items.OfType<Scene>().Single(scene => scene != open);
            Assert.That(Settings(created), Is.EqualTo(Settings(open)));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(640, 360, 800, 600, true, false)]
    [TestCase(360, 640, 480, 720, true, false)]
    [TestCase(640, 360, 360, 640, false, false)]
    [TestCase(360, 640, 640, 360, false, false)]
    [TestCase(640, 360, 480, 480, true, false)]
    [TestCase(640, 360, 800, 450, true, true)]
    public async Task New_scene_inherits_the_current_dock_layout_for_the_same_orientation(
        int width, int height, int newWidth, int newHeight, bool inheritsLayout, bool previewOnly)
    {
        (_, _, EditViewModel source) = await TestShell.OpenNewSceneAsync("new-scene-layout", width, height);
        try
        {
            var tabsToClose = source.DockHost.Factory.EnumerateTools()
                .Where(tool => previewOnly || tool.ToolContext.Extension is LibraryTabExtension)
                .ToArray();
            foreach (var tool in tabsToClose)
            {
                source.DockHost.CloseToolTab(tool.ToolContext);
            }
            var sourceLeft = source.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            sourceLeft.Proportion = sourceLeft.CollapsedProportion = 0.35;
            if (source.FindToolTab<TimelineTabViewModel>() is { } timeline)
                timeline.HeaderWidth.Value = 120;
            string captureName = $"{width}x{height}-to-{newWidth}x{newHeight}";
            CaptureDockLayout(source, $"{captureName}-source");
            // Rendering normalizes the proportions within each split.
            double sourceProportion = sourceLeft.Proportion;

            var dialog = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor);
            dialog.Name.Value = "AddedScene";
            dialog.Size.Value = new PixelSize(newWidth, newHeight);
            await dialog.Checking;
            await dialog.Create.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            var added = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(added.Scene.Name.Value, Is.EqualTo("AddedScene"));
            var addedLeft = added.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            var rootSplit = BeutlDockFactory.Traverse(added.DockHost.Layout.Value).OfType<IProportionalDock>()
                .Single(dock => dock.Id == DockIds.RootSplit);
            var player = BeutlDockFactory.Traverse(added.DockHost.Layout.Value).OfType<PlayerToolDockable>().Single();
            var addedTools = added.DockHost.Factory.EnumerateTools().ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(addedTools.Any(tool => tool.ToolContext.Extension is LibraryTabExtension), Is.EqualTo(!inheritsLayout));
                if (previewOnly)
                {
                    Assert.That(addedTools, Is.Empty);
                }
                else
                {
                    Assert.That(addedLeft.Proportion, Is.EqualTo(inheritsLayout ? sourceProportion : 0.25));
                    Assert.That(added.FindToolTab<TimelineTabViewModel>()!.HeaderWidth.Value,
                        Is.EqualTo(inheritsLayout ? 120 : TimelineTabViewModel.DefaultHeaderWidth));
                }
                Assert.That(rootSplit.Orientation, Is.EqualTo(newHeight > newWidth ? Orientation.Horizontal : Orientation.Vertical));
                Assert.That(addedLeft, Is.Not.SameAs(sourceLeft));
                Assert.That(player.Player, Is.SameAs(added.Player));
            });
            CaptureDockLayout(added, $"{captureName}-added");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static void CaptureDockLayout(EditViewModel editor, string name)
    {
        if (!HeadlessCapture.IsRequested) return;

        var view = new EditorHostView { DataContext = editor };
        var window = new Window { Content = view, Width = 1280, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            HeadlessCapture.SaveIfRequested(window, nameof(NewSceneEntryPointTests), name);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static NativeMenuItem FindMenuItem(NativeMenu menu, string header)
        => menu.Items.OfType<NativeMenuItem>().First(item => item.Header == header);

    private static void PressKey(TopLevel topLevel, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        topLevel.KeyPressQwerty(key, modifiers);
        topLevel.KeyReleaseQwerty(key, modifiers);
        HeadlessTestHelpers.Settle();
    }

    private static async Task SettleDialogAsync()
    {
        HeadlessTestHelpers.Render(4);
        await Task.Delay(300);
        HeadlessTestHelpers.Render(4);
    }

    // The new scene dialog of a new project, opened over a button while the disk has yet to answer.
    private sealed class HeldSceneDialog : IAsyncDisposable
    {
        private readonly HeldDisk _disk = new();

        private HeldSceneDialog(Project project)
        {
            Window = new Window { Width = 800, Height = 720, Content = Behind };
            Window.Show();
            Behind.Focus();
            ViewModel = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor, current: null, _disk.Exists);
            Dialog = new CreateNewScene { DataContext = ViewModel };
            Closed = Dialog.ShowAsync(Window);
        }

        // Behind the dialog, as the editor is: it has the focus when the dialog opens.
        public Button Behind { get; } = new();

        public Window Window { get; }

        public CreateNewSceneViewModel ViewModel { get; }

        public CreateNewScene Dialog { get; }

        public Task<FAContentDialogResult> Closed { get; }

        public TextBox NameBox { get; private set; } = null!;

        public IInputElement? Focused => Window.FocusManager!.GetFocusedElement();

        // folders are made in the project's folder first, where the new scene's folder goes.
        public static async Task<HeldSceneDialog> OpenAsync(string name, params string[] folders)
        {
            await TestReset.ResetShellAsync();
            Project project = await TestShell.CreateProjectAsync(name);
            foreach (string folder in folders)
                Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, folder));

            var scene = new HeldSceneDialog(project);
            await SettleDialogAsync();
            scene.NameBox = scene.Dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Text == scene.ViewModel.Name.Value);
            return scene;
        }

        // Clicks on the letters of the label: the rest of its width lets the click through to what is behind.
        public Task ClickLabelAsync(string text)
        {
            TextBlock label = Dialog.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == text);
            return ClickAsync(label, new Point(3, label.Bounds.Height / 2));
        }

        public Task ClickNameBoxAsync()
            => ClickAsync(NameBox, new Point(NameBox.Bounds.Width / 2, NameBox.Bounds.Height / 2));

        // Lets the disk answer, and waits until the answer has been applied.
        public async Task AnswerAsync()
        {
            _disk.Release();
            await ViewModel.Checking.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Settle();
        }

        public async ValueTask DisposeAsync()
        {
            _disk.Release();
            if (!Closed.IsCompleted)
                Dialog.Hide();
            await Closed;
            Window.Close();
            _disk.Dispose();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }

        // Clicks once the control is what a press there would hit, which the dialog coming in can put off.
        private async Task ClickAsync(Control control, Point at)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return Window.InputHitTest(control.TranslatePoint(at, Window)!.Value) is Visual hit
                           && (hit == control || control.IsVisualAncestorOf(hit));
                },
                message: $"The {control.GetType().Name} was never hit.");
            HeadlessTestHelpers.Click(control, at);
        }
    }
}
