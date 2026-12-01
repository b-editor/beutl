using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.OutputTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The Output tab's part of Export Checked Profiles: the check boxes of the profile picker, the toolbar button that
// turns into Stop, Stop After Current Profile and the strip that follows the run.
[TestFixture]
[NonParallelizable]
public sealed class OutputBatchUiTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private string? _pinnedProfiles;
    private bool _showPresets;

    // The picker keeps its pins and the tab it showed last for the whole app, and these tests change both.
    [SetUp]
    public void ResetPickerPreferences()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        _showPresets = Preferences.Default.Get(OutputPickerViewModel.ShowPresetsKey, true);
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, true);
    }

    [TearDown]
    public void RestorePickerPreferences()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, _showPresets);
    }

    [AvaloniaTest]
    public async Task A_profile_row_checks_its_profile_without_selecting_it_or_closing_the_picker()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-check");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.SelectedItem.Value = tab.Items[0];
        tab.Save();
        tab.Presets.AddItem(tab.Items[0].Context, "batch-ui-preset");
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            profileList.SelectedItem = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, tab.Items[0]));
            HeadlessTestHelpers.Render();
            PinnableLibraryItem? selected = presenter.SelectedProfile;
            Assert.Multiple(() =>
            {
                Assert.That(selected?.UserData, Is.SameAs(tab.Items[0]));
                Assert.That(VisibleCheckBoxes(presenter, "PART_ProfileListBox"), Has.Length.EqualTo(3));
            });

            OutputProfileItem target = tab.Items[2];
            CheckBox box = CheckBoxOf(presenter, target);
            ClickWhereShown(window, box);

            Assert.Multiple(() =>
            {
                Assert.That(target.IsChecked.Value, Is.True);
                Assert.That(box.IsChecked, Is.True);
                Assert.That(presenter.SelectedProfile, Is.SameAs(selected));
                Assert.That(tab.SelectedItem.Value, Is.SameAs(tab.Items[0]));
                Assert.That(PickerOf(window), Is.Not.Null, "The picker stays open.");
                Assert.That(SavedChecks(editor), Is.EqualTo(new[] { false, false, true }));
                Assert.That(UsageTracking.GetFeature(box), Is.EqualTo("Output.CheckProfile"));
            });

            presenter.ShowPresets = true;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.PresetItems!.Select(item => item.IsChecked), Is.Not.Empty.And.All.Null);
                Assert.That(CheckBoxesIn(presenter, "PART_PresetListBox"), Is.Not.Empty, "The preset rows are shown.");
                Assert.That(VisibleCheckBoxes(presenter, "PART_PresetListBox"), Is.Empty);
            });
        }
        finally
        {
            Close(window);
            RemovePreset(tab, "batch-ui-preset");
        }
    }

    // The check boxes take no focus, so the keyboard checks the selected row instead.
    [AvaloniaTest]
    public async Task Space_checks_the_selected_profile_and_keeps_the_selection_and_the_picker()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-space");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.SelectedItem.Value = tab.Items[0];
        tab.Save();
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            OutputProfileItem target = tab.Items[1];
            profileList.SelectedItem = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, target));
            profileList.Focus();
            HeadlessTestHelpers.Render();

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(target.IsChecked.Value, Is.True);
                Assert.That(tab.Items[0].IsChecked.Value, Is.False);
                Assert.That(presenter.SelectedProfile?.UserData, Is.SameAs(target));
                Assert.That(PickerOf(window), Is.Not.Null, "The picker stays open.");
                Assert.That(SavedChecks(editor), Is.EqualTo(new[] { false, true }));
            });

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render();

            Assert.That(target.IsChecked.Value, Is.False);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task A_check_survives_the_rows_being_rebuilt_by_a_search_and_a_pin()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-rebuild");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        OutputProfileItem target = tab.Items[1];
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ClickWhereShown(window, CheckBoxOf(presenter, target));
            Assert.That(target.IsChecked.Value, Is.True);

            presenter.SearchText = target.Context.Name.Value;
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 1, s_timeout);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ProfileItems!.Single().IsChecked, Is.SameAs(target.IsChecked));
                Assert.That(CheckBoxOf(presenter, target).IsChecked, Is.True);
            });

            presenter.SearchText = "";
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 3, s_timeout);
            HeadlessTestHelpers.Render();

            // Pinning rebuilds the rows too, and moves the profile to the top.
            ToggleButton pin = ToggleButtonOf(presenter, target, "PinButton");
            pin.IsChecked = true;
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ProfileItems![0].UserData, Is.SameAs(target));
                Assert.That(CheckBoxOf(presenter, target).IsChecked, Is.True);
                Assert.That(VisibleCheckBoxes(presenter, "PART_ProfileListBox").Count(box => box.IsChecked == true),
                    Is.EqualTo(1));
            });

            ClickWhereShown(window, CheckBoxOf(presenter, target));
            Assert.That(target.IsChecked.Value, Is.False);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_export_button_shows_the_checked_count_and_needs_one()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-button");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            Button export = view.FindControl<Button>("ExportCheckedButton")!;
            TextBlock count = view.FindControl<TextBlock>("CheckedCountText")!;
            Assert.Multiple(() =>
            {
                Assert.That(export.IsEffectivelyEnabled, Is.False);
                Assert.That(count.Text, Is.EqualTo("0"));
                Assert.That(ToolTip.GetTip(export), Is.EqualTo(Format(Strings.Output_ExportCheckedProfilesTip, 0)));
                Assert.That(view.FindControl<Button>("StopExportingButton")!.IsVisible, Is.False);
                Assert.That(view.FindControl<Button>("ExportingStatusButton")!.IsVisible, Is.False);
            });

            tab.Items[0].IsChecked.Value = true;
            tab.Items[2].IsChecked.Value = true;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(export.IsEffectivelyEnabled, Is.True);
                Assert.That(count.Text, Is.EqualTo("2"));
                Assert.That(ToolTip.GetTip(export), Is.EqualTo(Format(Strings.Output_ExportCheckedProfilesTip, 2)));
                Assert.That(UsageTracking.GetFeature(export), Is.EqualTo("Output.ExportChecked"));
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_strip_follows_a_run_and_stop_cancels_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-stop");
        using var tab = new OutputTabViewModel(editor);
        FakeOutputContext[] contexts = [new("alpha"), new("beta")];
        OutputProfileItem[] items = contexts.Select(context => AddChecked(tab, editor, context)).ToArray();
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            Button export = view.FindControl<Button>("ExportCheckedButton")!;
            Button stop = view.FindControl<Button>("StopExportingButton")!;
            Button strip = view.FindControl<Button>("ExportingStatusButton")!;
            ContentControl content = view.FindControl<ContentControl>("contentControl")!;
            double contentTop = content.TranslatePoint(default, view)!.Value.Y;

            ClickWhereShown(window, export);
            OutputBatchRun run = tab.CheckedRun.Value!;
            await contexts[0].Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(export.IsVisible, Is.False);
                Assert.That(stop.IsEffectivelyVisible, Is.True);
                Assert.That(strip.IsEffectivelyVisible, Is.True);
                Assert.That(StripText(strip), Is.EqualTo(Format(Strings.Output_ExportingProfile, 1, 2, "alpha")));
                Assert.That(content.TranslatePoint(default, view)!.Value.Y, Is.EqualTo(contentTop),
                    "The strip must not push the form down.");
            });

            ClickWhereShown(window, strip);
            Assert.That(tab.SelectedItem.Value, Is.SameAs(items[0]));

            ClickWhereShown(window, stop);
            await run.Completion.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.True);
                Assert.That(contexts[1].RunCount, Is.Zero);
                Assert.That(strip.IsEffectivelyVisible, Is.False);
                Assert.That(stop.IsVisible, Is.False);
                Assert.That(export.IsEffectivelyVisible, Is.True);
                Assert.That(content.TranslatePoint(default, view)!.Value.Y, Is.EqualTo(contentTop));
            });
        }
        finally
        {
            await EndAsync(tab, contexts);
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task Stop_after_current_profile_lets_it_finish_and_starts_no_more()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-after");
        using var tab = new OutputTabViewModel(editor);
        FakeOutputContext[] contexts = [new("alpha"), new("beta")];
        foreach (FakeOutputContext context in contexts)
        {
            AddChecked(tab, editor, context);
        }

        (Window window, OutputTabView view) = Show(tab);
        try
        {
            FAMenuFlyoutItem idleItem = OpenMoreMenuItem(window, view);
            Assert.That(idleItem.IsEffectivelyEnabled, Is.False, "There is no run to stop.");
            CloseMoreMenu(view);

            ClickWhereShown(window, view.FindControl<Button>("ExportCheckedButton")!);
            OutputBatchRun run = tab.CheckedRun.Value!;
            await contexts[0].Started.WaitAsync(s_timeout);

            FAMenuFlyoutItem item = OpenMoreMenuItem(window, view);
            Assert.Multiple(() =>
            {
                Assert.That(item.IsEffectivelyEnabled, Is.True);
                Assert.That(UsageTracking.GetFeature(item), Is.EqualTo("Output.StopExportCheckedAfterCurrent"));
            });
            ClickWhereShown(window, item);

            Assert.Multiple(() =>
            {
                Assert.That(run.IsStopRequested.Value, Is.True);
                Assert.That(contexts[0].CancellationRequested, Is.False);
                Assert.That(tab.CanStopExportingAfterCurrent.Value, Is.False);
            });

            contexts[0].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(contexts[1].RunCount, Is.Zero);
            });
        }
        finally
        {
            await EndAsync(tab, contexts);
            Close(window);
        }
    }

    private static (Window Window, OutputTabView View) Show(OutputTabViewModel tab)
    {
        var view = new OutputTabView { DataContext = tab };
        var window = new Window { Content = view, Width = 380, Height = 640 };
        window.Show();
        HeadlessTestHelpers.Render();
        return (window, view);
    }

    private static void Close(Window window)
    {
        window.Close();
        HeadlessTestHelpers.Settle();
    }

    // Opens the picker and switches it to its profiles; SetUp has it open on the presets.
    private static OutputPickerFlyoutPresenter OpenPicker(Window window, OutputTabView view)
    {
        ClickWhereShown(window, view.FindControl<DropDownButton>("ProfilesButton")!);
        OutputPickerFlyoutPresenter presenter = PickerOf(window)
            ?? throw new AssertionException("The profile picker did not open.");
        HeadlessTestHelpers.Render(2);
        ClickWhereShown(window, presenter.GetVisualDescendants().OfType<ToggleButton>()
            .Single(button => button.Name == "ProfilesTabButton"));
        Assert.That(presenter.ShowPresets, Is.False);
        HeadlessTestHelpers.Render(2);
        return presenter;
    }

    private static ListBox ListOf(OutputPickerFlyoutPresenter presenter, string name)
        => presenter.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == name);

    private static OutputPickerFlyoutPresenter? PickerOf(Window window)
        => window.OpenedPopups.Select(popup => popup.Child).OfType<OutputPickerFlyoutPresenter>().SingleOrDefault();

    private static CheckBox[] CheckBoxesIn(OutputPickerFlyoutPresenter presenter, string listName)
        => ListOf(presenter, listName)
            .GetVisualDescendants().OfType<CheckBox>()
            .Where(box => box.Name == "CheckButton")
            .ToArray();

    private static CheckBox[] VisibleCheckBoxes(OutputPickerFlyoutPresenter presenter, string listName)
        => CheckBoxesIn(presenter, listName).Where(box => box.IsEffectivelyVisible).ToArray();

    private static CheckBox CheckBoxOf(OutputPickerFlyoutPresenter presenter, OutputProfileItem profile)
        => VisibleCheckBoxes(presenter, "PART_ProfileListBox")
            .Single(box => box.DataContext is PinnableLibraryItem item && ReferenceEquals(item.UserData, profile));

    private static ToggleButton ToggleButtonOf(OutputPickerFlyoutPresenter presenter, OutputProfileItem profile, string name)
        => presenter.GetVisualDescendants().OfType<ToggleButton>()
            .Single(button => button.Name == name
                              && button.DataContext is PinnableLibraryItem item
                              && ReferenceEquals(item.UserData, profile));

    // Renders until the control is what a click at its center reaches, then clicks there.
    private static void ClickWhereShown(Window window, Control control)
    {
        for (int i = 0; i < 10 && !IsHit(window, control); i++)
        {
            HeadlessTestHelpers.Render();
        }

        Assert.That(IsHit(window, control), Is.True, $"{control.Name} is not under the pointer.");
        HeadlessTestHelpers.Click(control);
    }

    private static bool IsHit(Window window, Control control)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(control);
        if (topLevel == null) return false;
        Point center = HeadlessTestHelpers.Center(control, topLevel);
        return topLevel.InputHitTest(center) is Visual hit
               && (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control));
    }

    private static FAMenuFlyoutItem OpenMoreMenuItem(Window window, OutputTabView view)
    {
        Button more = view.FindControl<Button>("MoreButton")!;
        ClickWhereShown(window, more);
        HeadlessTestHelpers.Render(2);
        return ((FAMenuFlyout)more.Flyout!).Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Text == Strings.Output_StopAfterCurrentProfile);
    }

    private static void CloseMoreMenu(OutputTabView view)
    {
        view.FindControl<Button>("MoreButton")!.Flyout!.Hide();
        HeadlessTestHelpers.Render();
    }

    private static string? StripText(Button strip) => (strip.Content as TextBlock)?.Text;

    private static OutputProfileItem AddChecked(OutputTabViewModel tab, EditViewModel editor, FakeOutputContext context)
    {
        var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
        tab.Items.Add(item);
        item.IsChecked.Value = true;
        return item;
    }

    private static async Task EndAsync(OutputTabViewModel tab, IEnumerable<FakeOutputContext> contexts)
    {
        OutputBatchRun? run = tab.CheckedRun.Value;
        run?.StopNow();
        foreach (FakeOutputContext context in contexts)
        {
            context.Finish();
        }

        if (run != null)
        {
            await run.Completion.WaitAsync(s_timeout);
        }
    }

    private static void RemovePreset(OutputTabViewModel tab, string name)
    {
        foreach (OutputPresetItem preset in tab.Presets.Items.Where(preset => preset.Name.Value == name).ToArray())
        {
            tab.Presets.Items.Remove(preset);
        }
    }

    private static bool[] SavedChecks(EditViewModel editor)
        => JsonNode.Parse(File.ReadAllText(ProfilePath(editor)))!.AsArray()
            .Select(entry => entry!.AsObject().TryGetPropertyValue("Checked", out JsonNode? value)
                             && value!.GetValue<bool>())
            .ToArray();

    private static string ProfilePath(EditViewModel editor)
        => Path.Combine(TestShell.ProjectRoot(editor), EditorConstants.BeutlFolder, "output-profile.json");

    private static string Format(string format, params object[] args)
        => string.Format(CultureInfo.CurrentCulture, format, args);

    private sealed class TestCoreObject : CoreObject;

    // Shows a plain border in the tab instead of the form of a real profile.
    private sealed class FakeOutputExtension : OutputExtension
    {
        public static FakeOutputExtension Instance { get; } = new();

        public override bool IsSupported(Type type) => false;

        public override bool TryCreateControl(
            IEditorContext editorContext,
            IOutputContext context,
            IOutputExecutionController execution,
            [NotNullWhen(true)] out Control? control)
        {
            control = new Border();
            return true;
        }

        public override bool TryCreateContext(
            IEditorContext editorContext,
            [NotNullWhen(true)] out IOutputContext? context)
        {
            context = null;
            return false;
        }
    }

    private sealed class FakeOutputContext(string name) : IOutputContext
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _cancellationToken;

        public OutputExtension Extension => FakeOutputExtension.Instance;

        public CoreObject Object { get; } = new TestCoreObject
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"{name}.scene"))
        };

        public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>(name);

        public int RunCount { get; private set; }

        public Task Started => _started.Task;

        public bool CancellationRequested => _cancellationToken.IsCancellationRequested;

        public void Finish() => _finish.TrySetResult();

        public Task RunAsync(CancellationToken cancellationToken)
        {
            RunCount++;
            _cancellationToken = cancellationToken;
            _started.TrySetResult();
            return _finish.Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
        }

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }
    }
}
