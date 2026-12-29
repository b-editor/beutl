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
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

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
        });

        Press(host, Key.Apps);
        Assert.That(IsPinnedChecked(host), Is.True);
        Choose(host, Strings.NewToolTab_Pinned);
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsPinned.Value, Is.False);
            Assert.That(Focused(host), Is.SameAs(control));
            Assert.That(control.Classes, Does.Contain(":focus-visible"));
        });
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

    private static IInputElement? Focused(ControlHost host) => host.Window.FocusManager?.GetFocusedElement();

    private static FAMenuFlyoutItemBase[] Menu(ControlHost host)
        => [.. host.Window.GetVisualDescendants().OfType<FAMenuFlyoutItemBase>().Where(item => item.IsEffectivelyVisible)];

    private static string?[] MenuTexts(ControlHost host) => [.. Menu(host).Select(TextOf)];

    private static string? TextOf(FAMenuFlyoutItemBase item)
        => item is FAToggleMenuFlyoutItem toggle ? toggle.Text : (item as FAMenuFlyoutItem)?.Text;

    private static bool IsPinnedChecked(ControlHost host) => Menu(host).OfType<FAToggleMenuFlyoutItem>().Single().IsChecked;

    private static void Press(ControlHost host, Key key)
    {
        host.Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        host.Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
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

    // With the keyboard alone, as the menu was opened.
    private static void Choose(ControlHost host, string text)
    {
        FAMenuFlyoutItemBase item = Menu(host).Single(item => TextOf(item) == text);
        item.Focus(NavigationMethod.Directional);
        Press(host, Key.Enter);
        HeadlessTestHelpers.Render(3);
        Assert.That(Menu(host), Is.Empty);
    }
}
