using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Editor.Components.PathEditorTab;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class KeyMapSettingsTests
{
    [AvaloniaTest]
    public void The_shortcuts_of_a_command_are_beside_each_other()
    {
        var manager = TestShell.MainViewModel.ContextCommandManager;
        using var model = CreateModel(manager);
        var page = new KeyMapSettingsPage { DataContext = model };
        using var host = Show(page);
        page.FindControl<TextBox>("ShortcutSearchBox")!.Text = "extensions.refresh";
        HeadlessTestHelpers.Render();

        KeyMapSettingsGroup group = model.VisibleGroups.Value.Single();
        Assert.That(group.Title, Is.EqualTo(SettingsStrings.Keymap_FilesAndWindows));
        Assert.That(group.Items.Single().DisplayName, Is.EqualTo(SettingsStrings.Keymap_RefreshExtensions));
        Button[] buttons = [.. page.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Name == "AssignShortcutButton")];
        Assert.That(buttons.Select(button => ((KeyMapSettingsKey)button.DataContext!).KeyGesture.Value),
            Is.EqualTo(new[] { KeyGesture.Parse("F5"), KeyGesture.Parse("Ctrl+R"), KeyGesture.Parse("Cmd+R") }));
        Assert.That(buttons.Select(button => button.TranslatePoint(default, page)!.Value.Y).Distinct().Count(), Is.EqualTo(1));
        HeadlessCapture.SaveIfRequested(page, "keymap", "extensions-window");
    }

    [AvaloniaTest]
    public void Keys_are_written_as_the_menus_write_them()
    {
        var manager = TestShell.MainViewModel.ContextCommandManager;
        using var model = CreateModel(manager);
        var page = new KeyMapSettingsPage { DataContext = model };
        using var host = Show(page);
        page.FindControl<TextBox>("ShortcutSearchBox")!.Text = "timeline.nudgeLeftFrame";
        HeadlessTestHelpers.Render();

        Button button = page.GetVisualDescendants().OfType<Button>().Single(item => item is { IsEffectivelyVisible: true, Name: "AssignShortcutButton" });
        Assert.That(((KeyMapSettingsKey)button.DataContext!).KeyGesture.Value, Is.EqualTo(new KeyGesture(Key.OemComma)));
        Assert.That(button.GetVisualDescendants().OfType<TextBlock>().Single().Text, Is.EqualTo(","));

        foreach (string text in new[] { "Shift+,", "Shift+OemComma" })
        {
            page.FindControl<TextBox>("ShortcutSearchBox")!.Text = text;
            HeadlessTestHelpers.Settle();
            Assert.That(model.VisibleGroups.Value.SelectMany(group => group.Items).Select(item => item.Command.Definition.Id),
                Has.Member("timeline.nudgeLeftLarge"), text);
        }
    }

    [AvaloniaTest]
    public void Searching_by_command_or_gesture_shows_matching_rows()
    {
        var manager = CreateKeymap();
        using var model = CreateModel(manager);
        var page = new KeyMapSettingsPage { DataContext = model };
        using var host = Show(page);
        TextBox search = page.FindControl<TextBox>("ShortcutSearchBox")!;

        search.Text = "Shift+B";
        HeadlessTestHelpers.Settle();
        KeyMapSettingsItem binding = model.VisibleGroups.Value.SelectMany(group => group.Items)
            .Single(item => item.Command.Definition.Id == "pathEditor.bend");
        Assert.That(binding.Keys.Single().KeyGesture.Value, Is.EqualTo(KeyGesture.Parse("B")), "B does the same with Shift held.");

        search.Text = "no-shortcut-matches-this";
        HeadlessTestHelpers.Settle();
        Assert.That(model.HasResults.Value, Is.False);
        Assert.That(page.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == SettingsStrings.Keymap_NoResults), Is.True);

        search.Text = Strings.PathEditor_BendTool;
        HeadlessTestHelpers.Settle();
        Assert.That(model.VisibleGroups.Value.Single().Items.Select(item => item.Command.Definition.Id),
            Is.EqualTo(new[] { "pathEditor.bend" }));
        Assert.That(model.VisibleGroups.Value.Single().IsExpanded.Value, Is.True);
        HeadlessCapture.SaveIfRequested(page, "keymap", "search");
    }

    [AvaloniaTest]
    public void Every_command_of_the_app_has_one_row_in_a_group_of_what_it_does()
    {
        using var model = CreateModel(TestShell.MainViewModel.ContextCommandManager);

        Assert.Multiple(() =>
        {
            Assert.That(model.Group.Select(group => group.Title), Is.EqualTo(new[]
            {
                SettingsStrings.Keymap_Playback, Strings.Edit, Strings.Timeline, Strings.Preview, "3D",
                NodeGraphTabExtension.Instance.DisplayName, GraphEditorTabExtension.Instance.DisplayName, PathEditorTabExtension.Instance.DisplayName,
                SettingsStrings.Keymap_FilesAndWindows,
            }));
            Assert.That(model.Group.SelectMany(group => group.Items).Select(item => item.Command.Definition.Id), Is.Unique);
            Assert.That(model.Group[1].Items.Take(2).Select(item => item.CommandName), Is.EqualTo(new[] { Strings.Undo, Strings.Redo }));
            Assert.That(model.Group.SelectMany(group => group.Items).Where(item => item.Keys.Length > 3).Select(item => item.CommandName), Is.Empty);
            Assert.That(model.HasMatch(SettingsStrings.Keymap_RefreshExtensions), Is.True, "A row is found by what it is called.");
        });
    }

    [Test]
    public void A_key_takes_what_it_does_with_other_modifiers_held_along_when_it_changes()
    {
        var manager = CreateKeymap();
        ContextCommandEntry delete = manager.GetDefinitions<GraphEditorTabExtension>().Single(entry => entry.Definition.Id == "graphEditor.delete");
        var item = new KeyMapSettingsItem(delete, manager);
        Assert.That(item.Keys.Select(key => key.KeyGesture.Value), Is.EqualTo(new[] { new KeyGesture(Key.Delete), new KeyGesture(Key.Back) }));
        Assert.That(Runs(Key.Delete, KeyModifiers.Alt), Is.True);

        item.Keys[0].SetKeyGesture(new KeyGesture(Key.F7));
        Assert.Multiple(() =>
        {
            Assert.That(Runs(Key.F7, KeyModifiers.None), Is.True);
            Assert.That(Runs(Key.Delete, KeyModifiers.None), Is.False);
            Assert.That(Runs(Key.Delete, KeyModifiers.Alt), Is.False);
            Assert.That(Runs(Key.Back, KeyModifiers.Alt), Is.True);
            Assert.That(new KeyMapSettingsItem(delete, manager).Keys.Select(key => key.KeyGesture.Value),
                Is.EqualTo(new[] { new KeyGesture(Key.F7), new KeyGesture(Key.Back) }));
        });

        item.Reset();
        Assert.That(Runs(Key.Delete, KeyModifiers.Alt), Is.True);

        bool Runs(Key key, KeyModifiers modifiers)
            => ContextCommandManager.Matches(delete, new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    // As one that was given a key of its own before the key map stopped listing them.
    [Test]
    public void A_key_with_other_modifiers_held_is_listed_once_it_has_changed()
    {
        var manager = CreateKeymap();
        ContextCommandEntry bend = manager.GetDefinitions<PathEditorTabExtension>().Single(entry => entry.Definition.Id == "pathEditor.bend");
        manager.ChangeKeyGesture(bend, KeyGesture.Parse("F8"), ContextCommandManager.CurrentPlatform, gestureIndex: 1);

        Assert.That(new KeyMapSettingsItem(bend, manager).Keys.Select(key => key.KeyGesture.Value),
            Is.EqualTo(new[] { KeyGesture.Parse("B"), KeyGesture.Parse("F8") }));

        manager.ChangeKeyGesture(bend, KeyGesture.Parse("F9"), ContextCommandManager.CurrentPlatform);
        Assert.That(new KeyMapSettingsItem(bend, manager).Keys.Select(key => key.KeyGesture.Value),
            Is.EqualTo(new[] { KeyGesture.Parse("F9"), KeyGesture.Parse("F8") }), "It stays when the other key changes.");
    }

    [AvaloniaTest]
    public void A_conflict_in_the_same_control_is_shown_and_clears_after_reset()
    {
        var manager = CreateKeymap();
        using var model = CreateModel(manager);
        var page = new KeyMapSettingsPage { DataContext = model };
        using var host = Show(page, height: 540);
        page.FindControl<TextBox>("ShortcutSearchBox")!.Text = "timeline.toggle";
        var ripple = manager.GetDefinitions<TimelineTabExtension>().Single(entry => entry.Definition.Id == "timeline.toggleRippleMode");
        var platform = ContextCommandManager.CurrentPlatform;

        manager.ChangeKeyGesture(ripple, KeyGesture.Parse("S"), platform);
        HeadlessTestHelpers.Settle();
        string notice = string.Format(SettingsStrings.Keymap_Conflict, Strings.SlipTool);
        Assert.That(page.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == notice), Is.True);
        HeadlessCapture.SaveIfRequested(page, "keymap", "conflict");

        Button reset = page.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible
            && button.Name == "ResetShortcutButton" && button.DataContext is KeyMapSettingsItem item && item.Command == ripple);
        reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(ContextCommandManager.CurrentGestures(ripple).Single(), Is.EqualTo(KeyGesture.Parse("B")));
            Assert.That(manager.HasCustomKeyGestures(ripple, platform), Is.False);
            Assert.That(model.VisibleGroups.Value.SelectMany(group => group.Items).Select(item => item.ConflictMessage), Is.All.Null);
        });
    }

    [AvaloniaTest]
    public void Different_extensions_controls_and_mutually_exclusive_modes_can_share_keys()
    {
        var manager = CreateKeymap();
        var rename = manager.GetDefinitions<TimelineTabExtension>().Single(entry => entry.Definition.Id == "timeline.rename");
        manager.ChangeKeyGesture(rename, KeyGesture.Parse("B"), ContextCommandManager.CurrentPlatform);
        using var model = CreateModel(manager);
        string[] nonConflictingIds =
        [
            "timeline.rename", "timeline.toggleRippleMode", "pathEditor.bend",
            "timeline.exitRazorMode", "timeline.exitSlipMode", "timeline.exitSlideMode", "timeline.exitRollMode",
            "editor.shuttleBackwardFine", "graphEditor.previousKeyFrame"
        ];

        Assert.That(model.VisibleGroups.Value.SelectMany(group => group.Items)
            .Where(item => nonConflictingIds.Contains(item.Command.Definition.Id))
            .Select(item => item.ConflictMessage), Is.All.Null);
    }

    [AvaloniaTest]
    public void Commands_that_only_the_palette_can_run_are_not_listed()
    {
        var manager = CreateKeymap();
        manager.Register(MainViewExtension.Instance);
        using var model = CreateModel(manager);

        string[] listed = [.. model.Group.SelectMany(group => group.Items).Select(item => item.Command.Definition.Id)];

        Assert.Multiple(() =>
        {
            Assert.That(listed, Has.None.AnyOf(
                "main.openRecentProject", "main.openRecentFile", "main.changeTheme",
                "editor.goToMarker", "editor.addMarker", "editor.renameMarker", "timeline.saveAsTemplate"));
            // These ask the palette for their argument, and also run from a key.
            Assert.That(listed, Is.SupersetOf(new[]
            {
                "main.commitVersion", "editor.gotoTimecode", "timeline.rename", "timeline.split", "pathEditor.bend"
            }));
        });
    }

    [AvaloniaTest]
    public async Task A_key_saved_for_a_palette_only_command_is_left_for_other_handlers()
    {
        await TestReset.ResetShellAsync();
        try
        {
            var editor = await TestShell.OpenNewSceneEditorAsync("keymap-palette-only-key");
            var manager = CreateKeymap();
            ContextCommandEntry entry = manager.GetDefinitions<SceneEditorExtension>()
                .Single(command => command.Definition.Id == "editor.addMarker");
            manager.ChangeKeyGesture(entry, KeyGesture.Parse("F9"), ContextCommandManager.CurrentPlatform);
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F9 };

            manager.HandleKeyDown(SceneEditorExtension.Instance, editor, args);

            Assert.That(args.Handled, Is.False);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void Reset_removes_old_and_new_overrides_for_one_platform_and_restores_all_its_defaults()
    {
        var json = JsonNode.Parse("""
            {
              "Windows": { "timeline.delete": null },
              "WINDOWS": { "timeline.delete": ["F7", null, "F8"], "timeline.copy": "F6" },
              "OSX": { "timeline.delete": ["F9", "Back"] }
            }
            """)!.AsObject();
        var settings = new ContextCommandSettingsStore(json, persist: false);
        var manager = new ContextCommandManager(settings, new NotificationService());
        manager.Register(TimelineTabExtension.Instance);
        var entry = manager.GetDefinitions<TimelineTabExtension>().Single(command => command.Definition.Id == "timeline.delete");

        manager.ResetKeyGestures(entry, OSPlatform.Windows);

        Assert.Multiple(() =>
        {
            Assert.That(entry.KeyGestures.Where(gesture => gesture.Platform == OSPlatform.Windows).Select(gesture => gesture.KeyGesture),
                Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+Delete"), KeyGesture.Parse("Delete") }));
            Assert.That(settings.Restore("timeline.delete").Select(setting => setting.Platform), Is.EqualTo(new[] { OSPlatform.OSX }));
            Assert.That(settings.Restore("timeline.copy").Single().Gestures, Is.EqualTo(new[] { KeyGesture.Parse("F6") }));
            Assert.That(settings.Clear("timeline.delete", OSPlatform.Windows), Is.False);
        });
    }

    private static ContextCommandManager CreateKeymap()
    {
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(TimelineTabExtension.Instance);
        manager.Register(PathEditorTabExtension.Instance);
        manager.Register(GraphEditorTabExtension.Instance);
        manager.Register(SceneEditorExtension.Instance);
        return manager;
    }

    private static KeyMapSettingsPageViewModel CreateModel(ContextCommandManager manager)
        => new(manager, TestShell.MainViewModel.ExtensionProvider);

    private static ControlHost Show(KeyMapSettingsPage page, double height = 470)
        => new(new Window { Content = page, Width = 790, Height = height, RequestedThemeVariant = ThemeVariant.Dark });
}
