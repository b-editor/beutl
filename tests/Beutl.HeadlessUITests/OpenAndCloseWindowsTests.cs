using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The commands that open and close main windows (#5305): New Window, Open in New Window on a project of the project list, and
// Close Window, which takes Alt+F4 from Exit.
[TestFixture, NonParallelizable]
public sealed class OpenAndCloseWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum Way
    {
        Menu,
        Palette,
        Command,
    }

    [AvaloniaTest]
    [TestCase(Way.Menu)]
    [TestCase(Way.Palette)]
    [TestCase(Way.Command)]
    public async Task New_Window_opens_a_window_with_the_start_screen_beside_the_one_it_is_used_in(Way way)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel first = windows[0];
        Place(windows.WindowOf(first), 100, 80, 900, 600);
        await TwoMainWindows.OpenProjectAsync(first, TwoMainWindows.WriteProject("opener"));

        MainViewModel opened = await NewWindowAsync(windows, first, way);

        Window window = windows.WindowOf(opened);
        Assert.Multiple(() =>
        {
            Assert.That(window.IsVisible, Is.True);
            Assert.That(windows.Runtime.IsOpen(opened), Is.True);
            Assert.That(opened.ProjectList.ShowsStartScreen.Value, Is.True, "The new window shows the start screen.");
            Assert.That(opened.ProjectService.Sessions.Sessions, Is.Empty);
            Assert.That(
                first.ProjectService.Sessions.Sessions,
                Has.Count.EqualTo(1),
                "The first one keeps its project."
            );
            Assert.That(BoundsOf(window), Is.EqualTo((140, 120, 900d, 600d)));
        });
    }

    // Each one goes a step further than the one before, instead of over it.
    [AvaloniaTest]
    public async Task Two_new_windows_from_the_same_one_open_in_two_places()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel first = windows[0];
        Place(windows.WindowOf(first), 100, 80, 900, 600);

        MainViewModel second = await NewWindowAsync(windows, first, Way.Command);
        windows.Use(second);
        MainViewModel third = await NewWindowAsync(windows, first, Way.Command);

        Assert.Multiple(() =>
        {
            Assert.That(BoundsOf(windows.WindowOf(second)), Is.EqualTo((140, 120, 900d, 600d)));
            Assert.That(BoundsOf(windows.WindowOf(third)), Is.EqualTo((180, 160, 900d, 600d)));
        });
    }

    [AvaloniaTest]
    public async Task Nothing_opens_while_Beutl_exits()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel only = windows[0];
        string file = TwoMainWindows.WriteProject("exiting");
        await TwoMainWindows.OpenProjectAsync(only, file);
        RecentProjectItem entry = await EntryAsync(only, file);
        windows.StartExport(only, "intro");
        var question = new Question();
        only.ExitPrompt.ConfirmAsync = (_, _) => question.AskAsync();
        int made = windows.Made.Count;

        only.RequestExit(windows.Lifetime);
        await question.Asked.WaitAsync(s_timeout);

        await RunAsync(only, MainViewExtension.NewWindowCommandId);
        Assert.That(await only.ProjectList.OpenInNewWindowAsync(entry), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(windows.Made, Has.Count.EqualTo(made));
            Assert.That(
                only.ProjectService.Sessions.Find(file),
                Is.Not.Null,
                "The project is not closed for a window that cannot open."
            );
        });

        // The user stays.
        question.Answer(FAContentDialogResult.None);
        await only.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
    }

    [AvaloniaTest]
    public async Task A_project_of_this_window_moves_to_a_new_one_and_is_saved_on_the_way()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        Place(windows.WindowOf(first), 100, 80, 900, 600);
        string kept = TwoMainWindows.WriteProject("kept"),
            moved = TwoMainWindows.WriteProject("moved");
        await TwoMainWindows.OpenProjectAsync(first, kept);
        await TwoMainWindows.OpenProjectAsync(first, moved);
        Scene scene = TwoMainWindows.Edit(first, 41);

        MainViewModel? opened = await first.ProjectList.OpenInNewWindowAsync(await EntryAsync(first, moved));

        Assert.That(opened, Is.Not.Null);
        windows.Adopt(opened!);
        Assert.Multiple(() =>
        {
            Assert.That(
                opened!.ProjectService.Sessions.ActiveSession.Value?.IsAt(moved),
                Is.True,
                "The new window shows it."
            );
            Assert.That(first.ProjectService.Sessions.Find(moved), Is.Null, "The first window no longer has it.");
            Assert.That(first.ProjectService.Sessions.Find(kept), Is.Not.Null, "It keeps the other one.");
            Assert.That(
                TwoMainWindows.ReadDuration(scene),
                Is.EqualTo(MediaTime.FromSeconds(41)),
                "Saved as a close saves it."
            );
            Assert.That(
                BoundsOf(windows.WindowOf(opened!)),
                Is.EqualTo((140, 120, 900d, 600d)),
                "Beside the first one."
            );
        });
    }

    [AvaloniaTest]
    public async Task A_project_whose_close_is_refused_stays_and_no_window_opens()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        string file = TwoMainWindows.WriteProject("refused");
        await TwoMainWindows.OpenProjectAsync(first, file);
        Scene scene = TwoMainWindows.Edit(first, 41);
        var asked = new List<string>();
        first.EditorHost.ConfirmCloseWithoutSavingAsync = (project, _) =>
        {
            asked.Add(project);
            return Task.FromResult(false);
        };
        int made = windows.Made.Count;

        MainViewModel? opened;
        using (ShownMainWindows.FailToSave(scene))
            opened = await first.ProjectList.OpenInNewWindowAsync(await EntryAsync(first, file));

        Assert.Multiple(() =>
        {
            Assert.That(asked, Has.Count.EqualTo(1), "The user was asked, and kept it.");
            Assert.That(opened, Is.Null);
            Assert.That(windows.Made, Has.Count.EqualTo(made));
            Assert.That(first.ProjectService.Sessions.ActiveSession.Value?.IsAt(file), Is.True);
            Assert.That(TwoMainWindows.EditorOf(first).HistoryManager.CanUndo, Is.True, "With the edit.");
        });
    }

    [AvaloniaTest]
    public async Task A_project_that_another_window_has_brings_that_window_to_the_front()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (MainViewModel holder, MainViewModel asking) = (windows[0], windows[1]);
        string file = TwoMainWindows.WriteProject("held");
        await TwoMainWindows.OpenProjectAsync(holder, file);
        windows.Use(asking);
        RecentProjectItem entry = await EntryAsync(asking, file);
        int made = windows.Made.Count;

        Assert.That(await asking.ProjectList.OpenInNewWindowAsync(entry), Is.Null);

        await HeadlessTestHelpers.WaitUntilAsync(
            () => ReferenceEquals(windows.Runtime.LastUsedWindow, holder),
            s_timeout,
            "The window that has it is not in front."
        );
        Assert.Multiple(() =>
        {
            Assert.That(windows.Made, Has.Count.EqualTo(made));
            Assert.That(holder.ProjectService.Sessions.ActiveSession.Value?.IsAt(file), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_project_that_no_window_has_opens_in_a_new_one()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        string file = TwoMainWindows.WriteProject("closed");
        TestShell.Configuration.ViewConfig.UpdateRecentProject(file);

        MainViewModel? opened = await first.ProjectList.OpenInNewWindowAsync(await EntryAsync(first, file));

        Assert.That(opened, Is.Not.Null);
        windows.Adopt(opened!);
        Assert.Multiple(() =>
        {
            Assert.That(opened!.ProjectService.Sessions.ActiveSession.Value?.IsAt(file), Is.True);
            Assert.That(first.ProjectService.Sessions.Sessions, Is.Empty);
        });
    }

    // The entry of the project list, clicked as the user does.
    [AvaloniaTest]
    public async Task The_project_list_offers_it_for_a_project_and_moves_the_project()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel first = windows[0];
        string file = TwoMainWindows.WriteProject("listed");
        await TwoMainWindows.OpenProjectAsync(first, file);
        first.ProjectList.IsExpanded.Value = true;
        HeadlessTestHelpers.Render(2);
        ListBox list = ProjectListOf(windows.WindowOf(first));
        RecentProjectItem entry = await EntryAsync(first, file);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => RowOf(list, entry) is not null,
            s_timeout,
            "The entry has no row."
        );
        int made = windows.Made.Count;

        FAMenuFlyoutItem[] items = OpenMenu(list, entry, out FAMenuFlyout menu);
        Assert.That(items.Select(item => item.Text), Does.Contain(Strings.ProjectList_OpenInNewWindow));
        items
            .Single(item => item.Text == Strings.ProjectList_OpenInNewWindow)
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();

        await HeadlessTestHelpers.WaitUntilAsync(() => windows.Made.Count == made + 1, s_timeout, "No window opened.");
        MainViewModel opened = windows.Adopt((MainViewModel)windows.Made[^1].DataContext!);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => opened.ProjectService.Sessions.ActiveSession.Value?.IsAt(file) == true,
            s_timeout,
            "The new window does not show it."
        );
        Assert.That(first.ProjectService.Sessions.Find(file), Is.Null);
    }

    // It would leave a window behind with nothing in it. The project list steps aside on the start screen, and the start
    // screen's own menu has no such entry.
    [AvaloniaTest]
    public async Task The_start_screen_does_not_offer_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel first = windows[0];
        string file = TwoMainWindows.WriteProject("on-the-start-screen");
        TestShell.Configuration.ViewConfig.UpdateRecentProject(file);
        first.ProjectList.IsExpanded.Value = true;
        HeadlessTestHelpers.Render(2);
        EditorHostFallback startScreen = windows
            .WindowOf(first)
            .GetVisualDescendants()
            .OfType<EditorHostFallback>()
            .Single();
        ListBox list = startScreen.FindControl<ListBox>("recentList")!;
        RecentProjectItem? entry = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                entry = list.Items.OfType<RecentProjectItem>().FirstOrDefault(item => IsAt(item, file));
                return entry is not null && RowOf(list, entry) is not null;
            },
            s_timeout,
            "The start screen does not list the project."
        );

        FAMenuFlyoutItem[] items = OpenMenu(list, entry!, out FAMenuFlyout menu);
        menu.Hide();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(first.ProjectList.ShowsPane.Value, Is.False);
            Assert.That(items.Select(item => item.Text), Does.Not.Contain(Strings.ProjectList_OpenInNewWindow));
            Assert.That(items.Select(item => item.Text), Does.Contain(Strings.RenameMenu), "The menu is there.");
        });
    }

    // As the close button of the only window does, which asks what it asked before.
    [AvaloniaTest]
    public async Task Alt_F4_in_the_only_window_quits_as_before()
    {
        KeyGesture closeWindow = CloseWindowGesture();
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        MainViewModel only = windows[0];
        windows.StartExport(only, "intro");
        var titles = new List<string?>();
        only.ExitPrompt.ConfirmAsync = (dialog, _) =>
        {
            titles.Add(dialog.Title as string);
            return Task.FromResult(FAContentDialogResult.Primary);
        };

        Press(windows.WindowOf(only), closeWindow);

        await windows.WaitForAsync("exit");
        Assert.Multiple(() =>
        {
            Assert.That(titles, Is.EqualTo(new[] { Strings.ExitWhileExporting }));
            Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off", "exit" }));
        });
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    public async Task Alt_F4_closes_the_window_it_is_pressed_in_and_the_other_one_goes_on(int pressedIn)
    {
        KeyGesture closeWindow = CloseWindowGesture();
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, withKeys: true);
        (MainViewModel closed, MainViewModel left) = (windows[pressedIn], windows[1 - pressedIn]);
        windows.GoTo(closed);

        Press(windows.WindowOf(closed), closeWindow);

        await HeadlessTestHelpers.WaitUntilAsync(
            () => !windows.WindowOf(closed).IsVisible,
            s_timeout,
            "The window did not close."
        );
        await closed.WaitForDisposalAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(windows.Lifetime.Windows, Is.EqualTo(new[] { windows.WindowOf(left) }));
            Assert.That(windows.Runtime.IsOpen(left), Is.True);
            Assert.That(windows.Log, Is.Empty, "Beutl goes on.");
        });

        string file = TwoMainWindows.WriteProject("after-alt-f4");
        await TwoMainWindows.OpenProjectAsync(left, file);
        Scene scene = TwoMainWindows.Edit(left, 42);
        await left.MenuBar.SaveAll.ExecuteAsync();
        Assert.That(TwoMainWindows.ReadDuration(scene), Is.EqualTo(MediaTime.FromSeconds(42)));
    }

    [AvaloniaTest]
    public async Task Exit_closes_every_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, withKeys: true);

        FindMenuItem(windows.WindowOf(windows[0]), Strings.Exit).Command!.Execute(null);

        await windows.WaitForAsync("exit");
        Assert.Multiple(() =>
        {
            Assert.That(windows.Lifetime.Windows, Is.Empty);
            Assert.That(windows.Runtime.IsOpen(windows[0]) || windows.Runtime.IsOpen(windows[1]), Is.False);
        });
    }

    // The question about running exports, which is the one that says what happens.
    [AvaloniaTest]
    [TestCase(2, false, true)]
    [TestCase(2, true, false)]
    [TestCase(1, false, false)]
    [TestCase(1, true, false)]
    public async Task The_question_about_exports_says_what_the_user_closes(int count, bool exit, bool saysWindow)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(count);
        MainViewModel asked = windows[0];
        windows.StartExport(asked, "intro");
        var question = new Question();
        FAContentDialog? dialog = null;
        foreach (MainViewModel window in Enumerable.Range(0, count).Select(index => windows[index]))
        {
            window.ExitPrompt.ConfirmAsync = (shown, _) =>
            {
                dialog = shown;
                return question.AskAsync();
            };
        }

        if (exit)
            asked.RequestExit(windows.Lifetime);
        else
            windows.WindowOf(asked).Close();
        await question.Asked.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(
                dialog!.Title,
                Is.EqualTo(saysWindow ? Strings.CloseWindowWhileExporting : Strings.ExitWhileExporting)
            );
            Assert.That(
                dialog.PrimaryButtonText,
                Is.EqualTo(
                    saysWindow ? Strings.CloseWindowWhileExporting_StopAndClose : Strings.ExitWhileExporting_StopAndExit
                )
            );
        });

        // The user stays.
        question.Answer(FAContentDialogResult.None);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !asked.IsClosing && windows.Runtime.ExitUnderWay is null,
            s_timeout
        );
        await asked.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        Assert.That(windows.Runtime.IsOpen(asked), Is.True);
    }

    // Alt+F4 belongs to Close Window on Windows and Linux, and Exit keeps Cmd+Q on macOS. On macOS Cmd+Shift+W closes the
    // project, so Close Window has no key there.
    [Test]
    public void The_keys_of_Close_Window_and_Exit()
    {
        ContextCommandManager commands = CreateKeyMap([]);

        Assert.Multiple(() =>
        {
            Assert.That(
                Gestures(commands, MainViewExtension.CloseWindowCommandId),
                Is.EqualTo(Expected((OSPlatform.Windows, "Alt+F4"), (OSPlatform.Linux, "Alt+F4")))
            );
            Assert.That(
                Gestures(commands, MainViewExtension.ExitCommandId),
                Is.EqualTo(Expected((OSPlatform.OSX, "Cmd+Q")))
            );
            Assert.That(Gestures(commands, MainViewExtension.NewWindowCommandId), Is.Empty);
            Assert.That(
                OwnersOf(commands, OSPlatform.OSX, "Cmd+Q"),
                Is.EqualTo(new[] { MainViewExtension.ExitCommandId })
            );
            Assert.That(OwnersOf(commands, OSPlatform.OSX, "Cmd+Shift+W"), Is.EqualTo(new[] { "main.closeProject" }));
            foreach (OSPlatform platform in new[] { OSPlatform.Windows, OSPlatform.Linux })
            {
                Assert.That(
                    OwnersOf(commands, platform, "Alt+F4"),
                    Is.EqualTo(new[] { MainViewExtension.CloseWindowCommandId }),
                    platform.ToString()
                );
            }
        });
    }

    // The key map keeps keys by the id of a command, so a key that the user gave Exit stays with it. One who added a second key
    // has saved Alt+F4 with it, and the key closes the window first, as Close Window is looked at before Exit.
    [Test]
    public void A_key_that_the_user_gave_Exit_stays_with_it()
    {
        ContextCommandManager commands = CreateKeyMap(
            new JsonObject
            {
                ["WINDOWS"] = new JsonObject { [MainViewExtension.ExitCommandId] = new JsonArray("Ctrl+Q") },
                ["LINUX"] = new JsonObject { [MainViewExtension.ExitCommandId] = new JsonArray("Alt+F4", "Ctrl+Q") },
                ["OSX"] = new JsonObject { [MainViewExtension.ExitCommandId] = new JsonArray("Cmd+Alt+Q") },
            }
        );

        string[] ids = [.. commands.GetDefinitions<MainViewExtension>().Select(entry => entry.Definition.Id)];
        Assert.Multiple(() =>
        {
            Assert.That(
                Gestures(commands, MainViewExtension.ExitCommandId),
                Is.EquivalentTo(
                    Expected(
                        (OSPlatform.Windows, "Ctrl+Q"),
                        (OSPlatform.Linux, "Alt+F4"),
                        (OSPlatform.Linux, "Ctrl+Q"),
                        (OSPlatform.OSX, "Cmd+Alt+Q")
                    )
                )
            );
            Assert.That(
                Gestures(commands, MainViewExtension.ExitCommandId)
                    .Where(gesture => gesture.Platform == OSPlatform.Linux),
                Is.EqualTo(Expected((OSPlatform.Linux, "Alt+F4"), (OSPlatform.Linux, "Ctrl+Q"))),
                "In the order saved."
            );
            Assert.That(
                Gestures(commands, MainViewExtension.CloseWindowCommandId),
                Is.EqualTo(Expected((OSPlatform.Windows, "Alt+F4"), (OSPlatform.Linux, "Alt+F4")))
            );
            Assert.That(
                Array.IndexOf(ids, MainViewExtension.CloseWindowCommandId),
                Is.LessThan(Array.IndexOf(ids, MainViewExtension.ExitCommandId))
            );
        });
    }

    private static ContextCommandManager CreateKeyMap(JsonObject saved)
    {
        var commands = new ContextCommandManager(
            new ContextCommandSettingsStore(saved, persist: false),
            new NotificationService()
        );
        commands.Register(MainViewExtension.Instance);
        return commands;
    }

    private static (OSPlatform Platform, KeyGesture? Gesture)[] Gestures(ContextCommandManager commands, string id) =>
        [
            .. commands
                .GetDefinitions<MainViewExtension>()
                .Single(entry => entry.Definition.Id == id)
                .KeyGestures.Select(gesture => (gesture.Platform, gesture.KeyGesture)),
        ];

    private static (OSPlatform Platform, KeyGesture? Gesture)[] Expected(
        params (OSPlatform Platform, string Gesture)[] gestures
    ) => [.. gestures.Select(gesture => (gesture.Platform, (KeyGesture?)KeyGesture.Parse(gesture.Gesture)))];

    private static string[] OwnersOf(ContextCommandManager commands, OSPlatform platform, string gesture)
    {
        KeyGesture expected = KeyGesture.Parse(gesture);
        return
        [
            .. commands
                .GetDefinitions()
                .Where(entry => entry.KeyGestures.Any(g => g.Platform == platform && expected.Equals(g.KeyGesture)))
                .Select(entry => entry.Definition.Id),
        ];
    }

    // Alt+F4, which closes a window on Windows and Linux. macOS has no such key.
    private static KeyGesture CloseWindowGesture()
    {
        if (OperatingSystem.IsMacOS())
            Assert.Ignore("Alt+F4 closes no window on macOS.");

        return new KeyGesture(Key.F4, KeyModifiers.Alt);
    }

    private static void Press(Window window, KeyGesture gesture)
    {
        window.KeyPress(gesture.Key, (RawInputModifiers)gesture.KeyModifiers, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
    }

    // Used in from, which has the commands of a window with its view. Returns the window it opened, which windows closes then.
    private static async Task<MainViewModel> NewWindowAsync(ShownMainWindows windows, MainViewModel from, Way way)
    {
        int made = windows.Made.Count;
        switch (way)
        {
            case Way.Menu:
                FindMenuItem(windows.WindowOf(from), Strings.NewWindow).Command!.Execute(null);
                break;
            case Way.Palette:
                CommandPaletteViewModel palette = from.CommandPalette;
                palette.Open();
                palette.Query.Value = Strings.NewWindow;
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => palette.FilteredCommands.Any(IsNewWindow),
                    s_timeout,
                    "The palette does not list New Window."
                );
                palette.SelectedCommand.Value = palette.FilteredCommands.First(IsNewWindow);
                await palette.ExecuteSelectedAsync();
                break;
            default:
                await RunAsync(from, MainViewExtension.NewWindowCommandId);
                break;
        }

        HeadlessTestHelpers.Settle();
        Assert.That(windows.Made, Has.Count.EqualTo(made + 1), "No window opened.");
        return windows.Adopt((MainViewModel)windows.Made[^1].DataContext!);

        static bool IsNewWindow(CommandPaletteItemViewModel item) =>
            item.Command.Id == MainViewExtension.NewWindowCommandId && item.IsEnabled;
    }

    // As a key runs it, on the window.
    private static async Task RunAsync(MainViewModel window, string id)
    {
        ContextCommandDefinition definition = window
            .ContextCommandManager.GetDefinitions<MainViewExtension>()
            .Single(entry => entry.Definition.Id == id)
            .Definition;
        var execution = new ContextCommandExecution(id);
        if (definition.CanRun(window, execution))
            await definition.RunAsync(window, execution);
        HeadlessTestHelpers.Settle();
    }

    // An entry of the File menu in the window.
    private static MenuItem FindMenuItem(Window window, string header)
    {
        Menu menu = MainWindows.FindMainView(window)!.FindControl<Menu>("MenuBar")!;
        MenuItem file = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Strings.File));
        return file.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
    }

    private static async Task<RecentProjectItem> EntryAsync(MainViewModel window, string file)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () => window.ProjectList.Items.Any(item => IsAt(item, file)),
            s_timeout,
            "The project list does not list it."
        );
        return window.ProjectList.Items.First(item => IsAt(item, file));
    }

    private static bool IsAt(RecentProjectItem item, string file) =>
        string.Equals(Path.GetFullPath(item.FullName), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);

    private static ListBox ProjectListOf(Window window) =>
        window.GetVisualDescendants().OfType<ProjectListView>().Single().FindControl<ListBox>("projectList")!;

    private static ListBoxItem? RowOf(ListBox list, RecentProjectItem entry) =>
        list.GetRealizedContainers()
            .OfType<ListBoxItem>()
            .FirstOrDefault(item => ReferenceEquals(item.DataContext, entry));

    private static FAMenuFlyoutItem[] OpenMenu(ListBox list, RecentProjectItem entry, out FAMenuFlyout menu)
    {
        ListBoxItem row = RowOf(list, entry)!;
        menu = (FAMenuFlyout)row.ContextFlyout!;
        menu.ShowAt(row);
        HeadlessTestHelpers.Render();
        return [.. menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];
    }

    private static void Place(Window window, int x, int y, double width, double height)
    {
        window.Position = new PixelPoint(x, y);
        (window.Width, window.Height) = (width, height);
        HeadlessTestHelpers.Settle();
        Assert.That(BoundsOf(window), Is.EqualTo((x, y, width, height)));
    }

    private static (int X, int Y, double Width, double Height) BoundsOf(Window window) =>
        (window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height);

    private sealed class Question
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<FAContentDialogResult> _answer = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Asked => _asked.Task;

        public Task<FAContentDialogResult> AskAsync()
        {
            _asked.TrySetResult();
            return _answer.Task;
        }

        public void Answer(FAContentDialogResult answer) => _answer.TrySetResult(answer);
    }
}
