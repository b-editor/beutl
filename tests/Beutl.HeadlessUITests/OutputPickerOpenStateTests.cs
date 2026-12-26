using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.OutputTab.Views;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// What the output profile picker shows when it opens: the tab it showed last, with the row of the current profile
// selected.
[TestFixture]
[NonParallelizable]
public sealed class OutputPickerOpenStateTests
{
    private string? _pinnedProfiles;
    private bool _showPresets;

    [SetUp]
    public void SavePickerPreferences()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        _showPresets = Preferences.Default.Get(OutputPickerViewModel.ShowPresetsKey, true);
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
    }

    [TearDown]
    public void RestorePickerPreferences()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, _showPresets);
    }

    // Enter confirms the selected row, so the row the picker opens with has to be the current profile.
    [AvaloniaTest]
    public async Task Opening_on_the_profiles_selects_and_focuses_the_current_profile()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, false);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-open-profiles");
        using var tab = new OutputTabViewModel(editor);
        OutputProfileItem current = AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            PinnableLibraryItem row = RowOf(presenter, current);

            // One scope, so that a failure also reports what Space and Enter went on to do.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presenter.ShowPresets, Is.False);
                Assert.That(profileList.IsKeyboardFocusWithin, Is.True);
                Assert.That(profileList.SelectedItem, Is.SameAs(row));
                Assert.That(presenter.SelectedProfile, Is.SameAs(row));
                Assert.That(IsRowSelected(profileList, row), Is.True);

                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                HeadlessTestHelpers.Render();
                Assert.That(tab.Items.Where(profile => profile.IsChecked.Value), Is.EqualTo(new[] { current }));
                Assert.That(PickerOf(window), Is.Not.Null, "Space leaves the picker open.");

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                HeadlessTestHelpers.Render();
                Assert.That(PickerOf(window), Is.Null, "Enter closes the picker.");
                Assert.That(tab.SelectedItem.Value, Is.SameAs(current));
            }
        }
        finally
        {
            Close(window);
        }
    }

    // The profile list is hidden while the presets show, and takes the selection all the same.
    [AvaloniaTest]
    public async Task Opening_on_the_presets_selects_the_current_profile_too()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, true);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-open-presets");
        using var tab = new OutputTabViewModel(editor);
        OutputProfileItem current = AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            PinnableLibraryItem row = RowOf(presenter, current);
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ShowPresets, Is.True);
                Assert.That(presenter.SelectedProfile, Is.SameAs(row));
            });

            ClickWhereShown(TabButtonOf(presenter, "ProfilesTabButton"));
            HeadlessTestHelpers.Render(2);

            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ShowPresets, Is.False);
                Assert.That(presenter.SelectedProfile, Is.SameAs(row));
                Assert.That(profileList.SelectedItem, Is.SameAs(row));
                Assert.That(IsRowSelected(profileList, row), Is.True);
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_picker_reopens_on_the_tab_it_showed_last()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, true);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-reopen");
        using var tab = new OutputTabViewModel(editor);
        AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            Assert.That(presenter.ShowPresets, Is.True);

            ClickWhereShown(TabButtonOf(presenter, "ProfilesTabButton"));
            Assert.That(StoredShowPresets(), Is.False);
            presenter = Reopen(window, view);
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ShowPresets, Is.False);
                Assert.That(ListOf(presenter, "PART_ProfileListBox").IsKeyboardFocusWithin, Is.True);
            });

            ClickWhereShown(TabButtonOf(presenter, "PresetsTabButton"));
            Assert.That(StoredShowPresets(), Is.True);
            presenter = Reopen(window, view);
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ShowPresets, Is.True);
                Assert.That(ListOf(presenter, "PART_PresetListBox").IsKeyboardFocusWithin, Is.True);
            });

            // The Tab key switches the tab as the tab buttons do.
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ShowPresets, Is.False);
                Assert.That(StoredShowPresets(), Is.False);
            });
            presenter = Reopen(window, view);
            Assert.That(presenter.ShowPresets, Is.False);
        }
        finally
        {
            Close(window);
        }
    }

    // Leaves the tab with three profiles and the current one in the last row. A list with nothing selected selects its
    // first row when it takes the focus, which would hide a lost selection if the current profile were there.
    private static OutputProfileItem AddProfilesWithTheCurrentOneLast(OutputTabViewModel tab)
    {
        // A new scene starts with one profile.
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        Assert.That(tab.Items, Has.Count.EqualTo(3));

        // Named here, because the rows are sorted by name and the default names may tie.
        string[] names = ["alpha", "beta", "gamma"];
        for (int i = 0; i < names.Length; i++)
        {
            tab.Items[i].Context.Name.Value = names[i];
        }

        OutputProfileItem current = tab.Items[names.Length - 1];
        tab.SelectedItem.Value = current;
        return current;
    }

    private static (Window Window, OutputTabView View) Show(OutputTabViewModel tab)
    {
        var view = new OutputTabView { DataContext = tab };
        var window = new Window
        {
            Content = view,
            Width = 380,
            Height = 640,
        };
        window.Show();
        HeadlessTestHelpers.Render();
        return (window, view);
    }

    private static void Close(Window window)
    {
        window.Close();
        HeadlessTestHelpers.Settle();
    }

    // Opens the picker with its button and lets it take the focus, which it posts to the dispatcher.
    private static OutputPickerFlyoutPresenter OpenPicker(Window window, OutputTabView view)
    {
        ClickWhereShown(view.FindControl<DropDownButton>("ProfilesButton")!);
        OutputPickerFlyoutPresenter presenter = PickerOf(window)
            ?? throw new AssertionException("The profile picker did not open.");
        HeadlessTestHelpers.Render(2);
        return presenter;
    }

    // Closes the picker with the button that opened it, then opens it again. Every opening builds a new presenter.
    private static OutputPickerFlyoutPresenter Reopen(Window window, OutputTabView view)
    {
        ClickWhereShown(view.FindControl<DropDownButton>("ProfilesButton")!);
        Assert.That(PickerOf(window), Is.Null, "The profiles button closes its picker.");
        return OpenPicker(window, view);
    }

    private static bool StoredShowPresets() => Preferences.Default.Get(OutputPickerViewModel.ShowPresetsKey, true);

    private static OutputPickerFlyoutPresenter? PickerOf(Window window) =>
        window.OpenedPopups.Select(popup => popup.Child).OfType<OutputPickerFlyoutPresenter>().SingleOrDefault();

    private static ListBox ListOf(OutputPickerFlyoutPresenter presenter, string name) =>
        presenter.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == name);

    private static ToggleButton TabButtonOf(OutputPickerFlyoutPresenter presenter, string name) =>
        presenter.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == name);

    private static PinnableLibraryItem RowOf(OutputPickerFlyoutPresenter presenter, OutputProfileItem profile)
    {
        PinnableLibraryItem row = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, profile));
        Assert.That(presenter.ProfileItems![^1], Is.SameAs(row), "The current profile must be in the last row.");
        return row;
    }

    private static bool IsRowSelected(ListBox list, PinnableLibraryItem row) =>
        list.ContainerFromItem(row) is ListBoxItem { IsSelected: true };

    // Renders until the control is what a click at its center reaches, then clicks there.
    private static void ClickWhereShown(Control control)
    {
        for (int i = 0; i < 10 && !IsHit(control); i++)
        {
            HeadlessTestHelpers.Render();
        }

        Assert.That(IsHit(control), Is.True, $"{control.Name} is not under the pointer.");
        HeadlessTestHelpers.Click(control);
    }

    private static bool IsHit(Control control)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(control);
        if (topLevel == null)
            return false;
        Point center = HeadlessTestHelpers.Center(control, topLevel);
        return topLevel.InputHitTest(center) is Visual hit
            && (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control));
    }

    [AvaloniaTest]
    public async Task Clicking_the_shown_tab_keeps_it_checked_and_focuses_the_list()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, false);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-tab-click");
        using var tab = new OutputTabViewModel(editor);
        OutputProfileItem current = AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ToggleButton profilesTab = TabButtonOf(presenter, "ProfilesTabButton");
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");

            ClickWhereShown(profilesTab);
            HeadlessTestHelpers.Render(2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(presenter.ShowPresets, Is.False);
                Assert.That(profilesTab.IsChecked, Is.True);
                Assert.That(profileList.IsKeyboardFocusWithin, Is.True);

                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                HeadlessTestHelpers.Render();
                Assert.That(tab.Items.Where(profile => profile.IsChecked.Value), Is.EqualTo(new[] { current }));

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                HeadlessTestHelpers.Render();
                Assert.That(PickerOf(window), Is.Null);
                Assert.That(tab.SelectedItem.Value, Is.SameAs(current));
            }
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task Pinning_a_row_preserves_current_selection_and_list_focus()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, false);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-pin-selection");
        using var tab = new OutputTabViewModel(editor);
        OutputProfileItem current = AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            PinnableLibraryItem otherRow = presenter.ProfileItems!.First(item =>
                !ReferenceEquals(item.UserData, current)
            );

            // A row shows its pin only while the pointer is over the row.
            Control otherContainer = profileList.ContainerFromItem(otherRow)!;
            TopLevel topLevel = TopLevel.GetTopLevel(otherContainer)!;
            topLevel.MouseMove(HeadlessTestHelpers.Center(otherContainer, topLevel));
            HeadlessTestHelpers.Render();
            ToggleButton pinButton = otherContainer
                .GetVisualDescendants()
                .OfType<ToggleButton>()
                .Single(button => button.Name == "PinButton");

            ClickWhereShown(pinButton);
            HeadlessTestHelpers.Render(2);

            PinnableLibraryItem currentRow = presenter.ProfileItems!.Single(item =>
                ReferenceEquals(item.UserData, current)
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presenter.SelectedProfile, Is.SameAs(currentRow));
                Assert.That(profileList.SelectedItem, Is.SameAs(currentRow));
                Assert.That(IsRowSelected(profileList, currentRow), Is.True);
                Assert.That(profileList.IsKeyboardFocusWithin, Is.True);

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                HeadlessTestHelpers.Render();
                Assert.That(PickerOf(window), Is.Null);
                Assert.That(tab.SelectedItem.Value, Is.SameAs(current));
            }
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task Clearing_a_search_that_hid_the_selected_row_reselects_it()
    {
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, false);
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("picker-search-clear");
        using var tab = new OutputTabViewModel(editor);
        OutputProfileItem current = AddProfilesWithTheCurrentOneLast(tab);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");

            // The search rebuilds the rows after a typing pause, so wait for the rows rather than for a fixed time.
            presenter.SearchText = "alpha";
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 1);
            HeadlessTestHelpers.Render(2);
            Assert.That(presenter.SelectedProfile, Is.Null);

            presenter.SearchText = "";
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 3);
            HeadlessTestHelpers.Render(2);

            PinnableLibraryItem currentRow = presenter.ProfileItems!.Single(item =>
                ReferenceEquals(item.UserData, current)
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presenter.SelectedProfile, Is.SameAs(currentRow));
                Assert.That(profileList.SelectedItem, Is.SameAs(currentRow));
                Assert.That(IsRowSelected(profileList, currentRow), Is.True);

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                HeadlessTestHelpers.Render();
                Assert.That(PickerOf(window), Is.Null);
                Assert.That(tab.SelectedItem.Value, Is.SameAs(current));
            }
        }
        finally
        {
            Close(window);
        }
    }
}
