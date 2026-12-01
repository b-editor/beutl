using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

// What the output profile picker shows when it opens: the row of the current profile, selected.
[TestFixture]
[NonParallelizable]
public sealed class OutputPickerOpenStateTests
{
    private string? _pinnedProfiles;

    [SetUp]
    public void SavePickerPreferences()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
    }

    [TearDown]
    public void RestorePickerPreferences()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
    }

    // The profile list is hidden while the presets show, and takes the selection all the same.
    [AvaloniaTest]
    public async Task Opening_on_the_presets_selects_the_current_profile_too()
    {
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

            ClickWhereShown(window, TabButtonOf(presenter, "ProfilesTabButton"));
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

    // Opens the picker with its button and lets it take the focus, which it posts to the dispatcher.
    private static OutputPickerFlyoutPresenter OpenPicker(Window window, OutputTabView view)
    {
        ClickWhereShown(window, view.FindControl<DropDownButton>("ProfilesButton")!);
        OutputPickerFlyoutPresenter presenter = PickerOf(window)
            ?? throw new AssertionException("The profile picker did not open.");
        HeadlessTestHelpers.Render(2);
        return presenter;
    }

    private static OutputPickerFlyoutPresenter? PickerOf(Window window)
        => window.OpenedPopups.Select(popup => popup.Child).OfType<OutputPickerFlyoutPresenter>().SingleOrDefault();

    private static ListBox ListOf(OutputPickerFlyoutPresenter presenter, string name)
        => presenter.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == name);

    private static ToggleButton TabButtonOf(OutputPickerFlyoutPresenter presenter, string name)
        => presenter.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == name);

    private static PinnableLibraryItem RowOf(OutputPickerFlyoutPresenter presenter, OutputProfileItem profile)
    {
        PinnableLibraryItem row = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, profile));
        Assert.That(presenter.ProfileItems![^1], Is.SameAs(row), "The current profile must be in the last row.");
        return row;
    }

    private static bool IsRowSelected(ListBox list, PinnableLibraryItem row)
        => list.ContainerFromItem(row) is ListBoxItem { IsSelected: true };

    // Renders until the control is what a click at its center reaches, then clicks there.
    private static void ClickWhereShown(Window window, Control control)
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
        if (topLevel == null) return false;
        Point center = HeadlessTestHelpers.Center(control, topLevel);
        return topLevel.InputHitTest(center) is Visual hit
               && (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control));
    }
}
