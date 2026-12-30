using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The menu of an entry of the library has what its buttons do, for the keyboard too.
[TestFixture]
public sealed class LibraryEntryMenuTests
{
    private const string PinnedItemsKey = SelectLibraryItemDialogViewModel.PinnedItemsKey;
    private const string ShowTilesKey = SelectLibraryItemDialogViewModel.ShowTilesKey;

    private string _pinnedItems = "[]";
    private bool _showTiles;

    [SetUp]
    public void SetUp()
    {
        _pinnedItems = Preferences.Default.Get(PinnedItemsKey, "[]");
        _showTiles = Preferences.Default.Get(ShowTilesKey, true);
        Preferences.Default.Set(PinnedItemsKey, "[]");
        Preferences.Default.Set(ShowTilesKey, true);
    }

    [TearDown]
    public void TearDown()
    {
        Preferences.Default.Set(PinnedItemsKey, _pinnedItems);
        Preferences.Default.Set(ShowTilesKey, _showTiles);
    }

    [AvaloniaTest]
    public void The_keyboard_pins_an_entry_and_stays_on_it([Values] bool showTiles)
    {
        Preferences.Default.Set(ShowTilesKey, showTiles);
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl control = Entries(host).ElementAt(1);
        LibraryEntryViewModel entry = EntryOf(control);
        control.Focus(NavigationMethod.Tab);

        Press(host, Key.Apps);
        Assert.That(IsPinnedChecked(host), Is.False);
        Choose(host, Strings.NewToolTab_Pinned);

        Assert.Multiple(() =>
        {
            Assert.That(library.Kinds[(int)LibraryKind.Effects].Sections[0].Items, Is.EqualTo(new[] { entry }));
            Assert.That(Focused(host), Is.SameAs(control));
            Assert.That(control.Classes, Does.Contain(":focus-visible"));
            Assert.That(PinButtonName(control), Is.EqualTo(Strings.NewToolTab_Unpin));
        });

        Press(host, Key.Apps);
        Assert.That(IsPinnedChecked(host), Is.True);
        Choose(host, Strings.NewToolTab_Pinned);
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsPinned.Value, Is.False);
            Assert.That(Focused(host), Is.SameAs(control));
            Assert.That(control.Classes, Does.Contain(":focus-visible"));
            Assert.That(PinButtonName(control), Is.EqualTo(Strings.NewToolTab_Pin));
        });
    }

    // Avalonia opens a menu with it on Windows only, and the platform of the tests is like the others.
    [AvaloniaTest]
    public void Shift_F10_opens_the_menu_too()
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl control = Entries(host).First();
        control.Focus(NavigationMethod.Tab);

        Press(host, Key.F10);
        Assert.That(Menu(host), Is.Empty);
        Press(host, Key.F10, RawInputModifiers.Shift);
        Choose(host, Strings.NewToolTab_Pinned);

        Assert.Multiple(() =>
        {
            Assert.That(EntryOf(control).IsPinned.Value, Is.True);
            Assert.That(Focused(host), Is.SameAs(control));
            Assert.That(control.Classes, Does.Contain(":focus-visible"));
        });
    }

    // The pointer stays on the entry when the menu is a window of its own. Here the menu is drawn over the entry and takes the
    // pointer, so the entry is kept as it is under it.
    [AvaloniaTest]
    public void The_pin_button_says_what_it_does_after_the_menu_pinned()
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl control = Entries(host).First();
        control.IsPlaying = true;

        RightClick(host, control);
        Assert.That(PinButtonName(control), Is.EqualTo(Strings.NewToolTab_Pin));
        Choose(host, Strings.NewToolTab_Pinned);

        Assert.That(PinButtonName(control), Is.EqualTo(Strings.NewToolTab_Unpin));
    }

    // Each pin builds the pinned entries again.
    [AvaloniaTest]
    public void The_keyboard_goes_on_where_an_entry_was_unpinned()
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        LibraryEntryViewModel[] pinned = [.. library.Kinds[(int)LibraryKind.Effects].Entries.Take(3)];
        foreach (LibraryEntryViewModel entry in pinned)
            library.SetPinned(entry, true);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        Entries(host).ElementAt(1).Focus(NavigationMethod.Tab);

        Unpin();
        Assert.That(FocusedEntry(), Is.EqualTo((pinned[2], true)), "The next one takes its place.");
        Unpin();
        Assert.That(FocusedEntry(), Is.EqualTo((pinned[0], true)), "It was the last one of the row.");
        Unpin();
        Assert.That(FocusedEntry(), Is.EqualTo((pinned[0], false)), "Nothing is pinned any more, so it is found in its category.");
        Assert.That(((Control)Focused(host)!).Classes, Does.Contain(":focus-visible"));

        void Unpin()
        {
            Press(host, Key.Apps);
            Choose(host, Strings.NewToolTab_Pinned);
        }

        (LibraryEntryViewModel, bool) FocusedEntry()
        {
            var control = (LibraryEntryControl)Focused(host)!;
            return (EntryOf(control), control.FindAncestorOfType<LibrarySectionView>()!.Section!.IsPinned);
        }
    }

    // Settings sync can unpin several at once.
    [AvaloniaTest]
    public void The_keyboard_goes_to_the_next_entry_that_is_still_pinned([Values] bool isLast)
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        LibraryEntryViewModel[] pinned = [.. library.Kinds[(int)LibraryKind.Effects].Entries.Take(isLast ? 3 : 5)];
        foreach (LibraryEntryViewModel entry in pinned)
            library.SetPinned(entry, true);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        Entries(host).ElementAt(2).Focus(NavigationMethod.Tab);

        library.SetPinned(pinned[0], false);
        library.SetPinned(pinned[2], false);
        HeadlessTestHelpers.Render(3);

        var control = (LibraryEntryControl)Focused(host)!;
        Assert.That(EntryOf(control), Is.SameAs(pinned[isLast ? 1 : 3]));
        Assert.That(control.FindAncestorOfType<LibrarySectionView>()!.Section!.IsPinned, Is.True);
    }

    [AvaloniaTest]
    public void The_keyboard_stays_in_view_when_the_last_entry_is_unpinned()
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        LibraryEntryViewModel last = library.Kinds[(int)LibraryKind.Effects].Entries.Last();
        library.SetPinned(last, true);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        Entries(host).First().Focus(NavigationMethod.Tab);

        Press(host, Key.Apps);
        Choose(host, Strings.NewToolTab_Pinned);

        var control = (LibraryEntryControl)Focused(host)!;
        ScrollViewer scroll = control.FindAncestorOfType<ScrollViewer>()!;
        Rect bounds = control.Bounds.WithX(0).WithY(0).TransformToAABB(control.TransformToVisual(scroll)!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(EntryOf(control), Is.SameAs(last));
            Assert.That(scroll.Offset.Y, Is.GreaterThan(0));
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(0));
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(scroll.Bounds.Height));
        });
    }

    // A click gives an entry the focus too, but the list doesn't go after it from under the pointer.
    [AvaloniaTest]
    public void The_list_stays_in_place_when_the_pointer_unpins_the_last_entry()
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        LibraryEntryViewModel last = library.Kinds[(int)LibraryKind.Effects].Entries.Last();
        library.SetPinned(last, true);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl control = Entries(host).First();
        ScrollViewer scroll = control.FindAncestorOfType<ScrollViewer>()!;

        // The button shows under the pointer.
        host.Window.MouseMove(HeadlessTestHelpers.Center(control, host.Window));
        HeadlessTestHelpers.Render(3);
        Avalonia.Point point = HeadlessTestHelpers.Center(Button(control, "PART_PinButton"), host.Window);
        host.Window.MouseMove(point);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(5);

        Assert.Multiple(() =>
        {
            Assert.That(last.IsPinned.Value, Is.False);
            Assert.That(scroll.Offset.Y, Is.Zero);
        });
    }

    // A picker of the property panel changes the same pins.
    [AvaloniaTest]
    public void The_menu_does_what_it_shows_when_the_pin_changes_meanwhile([Values] bool wasPinned)
    {
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, null);
        library.SelectedKind.Value = LibraryKind.Effects;
        LibraryEntryViewModel entry = library.Kinds[(int)LibraryKind.Effects].Entries.First();
        library.SetPinned(entry, wasPinned);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        // The one in its category stays when the pinned section goes.
        Entries(host).Last(control => EntryOf(control) == entry).Focus(NavigationMethod.Tab);

        Press(host, Key.Apps);
        library.SetPinned(entry, !wasPinned);
        HeadlessTestHelpers.Render(3);
        Assert.That(IsPinnedChecked(host), Is.EqualTo(wasPinned));
        Choose(host, Strings.NewToolTab_Pinned);

        Assert.That(entry.IsPinned.Value, Is.EqualTo(!wasPinned));
    }

    [AvaloniaTest]
    public async Task The_menu_says_why_when_the_entry_can_no_longer_be_added()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync($"library-menu-{Guid.NewGuid():N}")).Editor;
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(1), 0);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(editor.Scene.Children.Single());
        using var library = new LibraryTabViewModel(editor);
        library.SelectedKind.Value = LibraryKind.Effects;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl control = Entries(host).First();
        string text = library.FindAddTarget(EntryOf(control)).Text;

        control.Focus(NavigationMethod.Tab);
        Press(host, Key.Apps);
        selection.Select(null);
        Choose(host, text);

        Button add = Button(control, "PART_AddButton");
        await HeadlessTestHelpers.WaitUntilAsync(() => ToolTip.GetIsOpen(add));
        Assert.That(ToolTip.GetTip(add), Is.EqualTo(library.FindAddTarget(EntryOf(control)).Text));
    }

    [AvaloniaTest]
    public async Task A_right_click_shows_the_same_menu_which_adds_the_entry()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync($"library-menu-{Guid.NewGuid():N}")).Editor;
        using var library = new LibraryTabViewModel(editor);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl tile = Entries(host).First(entry => EntryOf(entry).Type == typeof(RectShape));

        RightClick(host, tile);
        Assert.That(MenuTexts(host), Is.EqualTo(new[] { Strings.Library_AddAtPlayhead, Strings.NewToolTab_Pinned }));
        Choose(host, Strings.Library_AddAtPlayhead);

        await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
        Assert.That(editor.Scene.Children.Single().Objects.Single(), Is.TypeOf<RectShape>());
    }

    [AvaloniaTest]
    public async Task The_menu_leaves_out_what_cannot_be_added()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync($"library-menu-{Guid.NewGuid():N}")).Editor;
        using var library = new LibraryTabViewModel(editor);
        library.SelectedKind.Value = LibraryKind.Audio;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl tile = Entries(host).First();

        RightClick(host, tile);

        Assert.That(library.FindAddTarget(EntryOf(tile)).CanAdd, Is.False);
        Assert.That(MenuTexts(host), Is.EqualTo(new[] { Strings.NewToolTab_Pinned }));
    }

    private static IEnumerable<LibraryEntryControl> Entries(ControlHost host)
        => host.Window.GetVisualDescendants().OfType<LibraryEntryControl>().Where(entry => entry.IsEffectivelyVisible);

    private static LibraryEntryViewModel EntryOf(LibraryEntryControl control) => (LibraryEntryViewModel)control.DataContext!;

    private static Button Button(LibraryEntryControl control, string part)
        => control.GetVisualDescendants().OfType<Button>().Single(button => button.Name == part);

    private static string? PinButtonName(LibraryEntryControl control)
        => AutomationProperties.GetName(Button(control, "PART_PinButton"));

    private static IInputElement? Focused(ControlHost host) => host.Window.FocusManager?.GetFocusedElement();

    private static FAMenuFlyoutItemBase[] Menu(ControlHost host)
        => [.. host.Window.GetVisualDescendants().OfType<FAMenuFlyoutItemBase>().Where(item => item.IsEffectivelyVisible)];

    private static string?[] MenuTexts(ControlHost host) => [.. Menu(host).Select(TextOf)];

    private static string? TextOf(FAMenuFlyoutItemBase item)
        => item is FAToggleMenuFlyoutItem toggle ? toggle.Text : (item as FAMenuFlyoutItem)?.Text;

    private static bool IsPinnedChecked(ControlHost host) => Menu(host).OfType<FAToggleMenuFlyoutItem>().Single().IsChecked;

    private static void Press(ControlHost host, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        host.Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        host.Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        HeadlessTestHelpers.Render(3);
    }

    private static void RightClick(ControlHost host, Control control)
    {
        Avalonia.Point point = HeadlessTestHelpers.Center(control, host.Window);
        host.Window.MouseMove(point);
        host.Window.MouseDown(point, MouseButton.Right);
        host.Window.MouseUp(point, MouseButton.Right);
        HeadlessTestHelpers.Render(3);
    }

    // With the arrow keys and Enter alone, from where the menu has the focus when it opens.
    private static void Choose(ControlHost host, string text)
    {
        FAMenuFlyoutItemBase[] items = Menu(host);
        FAMenuFlyoutItemBase item = items.Single(item => TextOf(item) == text);
        for (int i = 0; i < items.Length && !ReferenceEquals(Focused(host), item); i++)
            Press(host, Key.Down);

        Assert.That(Focused(host), Is.SameAs(item));
        Press(host, Key.Enter);
        HeadlessTestHelpers.Render(3);
        Assert.That(Menu(host), Is.Empty);
    }
}
