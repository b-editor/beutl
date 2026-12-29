using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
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
            // The keys reach the name in the dialog, not the window behind, and Enter leaves the dialog open.
            TextBox name = NameBoxOf(dialog);
            Assert.That(name.IsFocused, Is.True);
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
                Assert.That(name.IsFocused, Is.True);
                Assert.That(name.SelectedText, Is.EqualTo("Scene2"));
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

    // #6218: the dialog has the keys until it has faded out, and takes a second Enter as one more click on Create. The
    // clicks are raised here, as whether a second key press still comes in time depends on the machine.
    [AvaloniaTest]
    public async Task A_second_Enter_while_the_dialog_closes_creates_no_second_scene()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-twice");
        await scene.AnswerAsync();
        int clicks = 0;
        scene.Dialog.PrimaryButtonClick += (_, _) => clicks++;

        Button create = scene.Dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await scene.Closed.WaitAsync(TestLimits.Hang);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(clicks, Is.EqualTo(2));
            Assert.That(scene.Project.Items.OfType<Scene>().Select(item => item.Name.Value), Is.EqualTo(new[] { "new-scene-twice", "Scene1" }));
        });
    }

    // A name that is taken disables the button, and Enter then does nothing either.
    [AvaloniaTest]
    public async Task Enter_leaves_the_dialog_open_while_the_scene_cannot_be_created()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-taken", "taken");
        await scene.AnswerAsync();
        scene.Window.KeyTextInput("taken");
        await scene.AnswerAsync();
        Assert.That(scene.ViewModel.CanCreate.Value, Is.False);

        PressKey(scene.Window, PhysicalKey.Enter);
        await SettleDialogAsync();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Closed.IsCompleted, Is.False);
            Assert.That(scene.NameBox.IsFocused, Is.True);
            Assert.That(scene.Project.Items.OfType<Scene>().Count(), Is.EqualTo(1));
        });
    }

    // The view model keeps the number from before a text that is none, which the scene must not be made with.
    [AvaloniaTest]
    [TestCase("width", "1280")]
    [TestCase("height", "720")]
    [TestCase("sample rate", "48000")]
    public async Task A_text_that_is_no_number_blocks_creation_until_it_is_corrected(string field, string corrected)
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-no-number");
        await scene.AnswerAsync();
        Control editor = field == "sample rate"
            ? scene.Dialog.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "SampleRateBox")
            : scene.Dialog.GetVisualDescendants().OfType<Vector2Editor<int>>().Single();
        TextBox box = editor.GetVisualDescendants().OfType<TextBox>().ElementAt(field == "height" ? 1 : 0);
        void Type(string text)
        {
            box.Focus();
            box.SelectAll();
            scene.Window.KeyTextInput(text);
            HeadlessTestHelpers.Settle();
        }

        Assert.That(scene.ViewModel.CanCreate.Value, Is.True);
        Type("abc");
        Assert.That((box.Text, scene.ViewModel.CanCreate.Value), Is.EqualTo(("abc", false)));

        Type(corrected);
        Assert.That((box.Text, scene.ViewModel.CanCreate.Value), Is.EqualTo((corrected, true)));
    }

    // The fields are those of the new project dialog, and the dialog is as high as they are, also with an error among
    // them. In a small window it shrinks, and the last field can be scrolled to.
    [AvaloniaTest]
    public async Task The_dialog_is_as_high_as_its_fields_and_shrinks_with_the_window()
    {
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync("new-scene-fields", "taken");
        await scene.AnswerAsync();
        await SettleDialogAsync();
        Border box = scene.Dialog.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "BackgroundElement");
        ScrollViewer scroller = scene.Dialog.GetVisualDescendants().OfType<NewDocumentFields>().Single().FindAncestorOfType<ScrollViewer>()!;
        Button create = scene.Dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");
        ComboBox channels = scene.Dialog.GetVisualDescendants().OfType<ComboBox>().Single(field => !field.IsEditable);
        Rect In(Control control) => new(control.TranslatePoint(default, box)!.Value, control.Bounds.Size);
        bool Scrolls() => scroller.Extent.Height > scroller.Viewport.Height + 0.5;

        double height = box.Bounds.Height;
        Assert.Multiple(() =>
        {
            Assert.That(box.Bounds.Width, Is.EqualTo(420));
            Assert.That(height, Is.LessThan(scene.Dialog.DialogHeight));
            Assert.That(Scrolls(), Is.False);
            Assert.That(box.Bounds.Width - In(create).Right, Is.EqualTo(24).Within(1));
            Assert.That(In((Border)channels.Parent!).Right, Is.EqualTo(In(create).Right).Within(1));
        });
        HeadlessCapture.SaveIfRequested(scene.Window, nameof(NewSceneEntryPointTests), "dialog");

        scene.ViewModel.Name.Value = "taken";
        scene.ViewModel.Width.Value = 0;
        await scene.AnswerAsync();
        await SettleDialogAsync();
        Assert.Multiple(() =>
        {
            Assert.That(box.Bounds.Height, Is.GreaterThan(height + 30), "The errors have room of their own.");
            Assert.That(Scrolls(), Is.False);
            Assert.That(
                scene.Dialog.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text),
                Is.SupersetOf(new[] { MessageStrings.AlreadyExists, MessageStrings.ValueLessThanOrEqualToZero }));
        });
        HeadlessCapture.SaveIfRequested(scene.Window, nameof(NewSceneEntryPointTests), "dialog-errors");

        scene.Window.Width = 360;
        scene.Window.Height = 360;
        await SettleDialogAsync();
        Assert.Multiple(() =>
        {
            Assert.That(box.Bounds.Size, Is.EqualTo(new Size(360 - 48, 360 - 48)));
            Assert.That(Scrolls(), Is.True);
        });
        scroller.ScrollToEnd();
        await SettleDialogAsync();
        HeadlessCapture.SaveIfRequested(scene.Window, nameof(NewSceneEntryPointTests), "dialog-small-window");
        Assert.That(In((Border)channels.Parent!).Bottom, Is.LessThanOrEqualTo(In(scroller).Bottom + 0.5));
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

    // #6170: the free name can come after the dialog selected the proposed one.
    [AvaloniaTest]
    public async Task A_name_selected_as_a_whole_stays_selected_when_the_free_one_replaces_it()
    {
        // The free name, Scene10, is longer than the proposed one.
        await using HeldSceneDialog scene = await HeldSceneDialog.OpenAsync(
            "new-scene-selected", [.. Enumerable.Range(1, 9).Select(number => $"Scene{number}")]);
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

    private static TextBox NameBoxOf(CreateNewScene dialog)
        => dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "NameBox");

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
            Project = project;
            Window = new Window { Width = 800, Height = 720, Content = Behind };
            Window.Show();
            Behind.Focus();
            ViewModel = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor, current: null, _disk.Exists);
            Dialog = new CreateNewScene { DataContext = ViewModel };
            Closed = Dialog.ShowAsync(Window);
        }

        public Project Project { get; }

        // Behind the dialog, as the editor is: it has the focus when the dialog opens.
        public Button Behind { get; } = new();

        public Window Window { get; }

        public CreateNewSceneViewModel ViewModel { get; }

        public CreateNewScene Dialog { get; }

        public Task<FAContentDialogResult> Closed { get; }

        public TextBox NameBox => NameBoxOf(Dialog);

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
            return scene;
        }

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
    }
}
