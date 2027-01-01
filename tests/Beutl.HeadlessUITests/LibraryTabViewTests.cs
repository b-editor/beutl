using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using AvaPoint = Avalonia.Point;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryTabViewTests
{
    private const string PinnedItemsKey = SelectLibraryItemDialogViewModel.PinnedItemsKey;
    private const string ShowTilesKey = SelectLibraryItemDialogViewModel.ShowTilesKey;

    private string _pinnedItems = "[]";
    private bool _showTiles;
    private KeyValuePair<string, LibraryTabDisplayMode>[] _tabs = [];

    [SetUp]
    public void SetUp()
    {
        _pinnedItems = Preferences.Default.Get(PinnedItemsKey, "[]");
        _showTiles = Preferences.Default.Get(ShowTilesKey, true);
        _tabs = [.. TestShell.Configuration.EditorConfig.LibraryTabDisplayModes];
        Preferences.Default.Set(PinnedItemsKey, "[]");
        Preferences.Default.Set(ShowTilesKey, true);
    }

    [TearDown]
    public void TearDown()
    {
        Preferences.Default.Set(PinnedItemsKey, _pinnedItems);
        Preferences.Default.Set(ShowTilesKey, _showTiles);
        foreach (KeyValuePair<string, LibraryTabDisplayMode> tab in _tabs)
            TestShell.Configuration.EditorConfig.LibraryTabDisplayModes[tab.Key] = tab.Value;
    }

    // The library and the pickers of the property panel have the pins in common, whichever changes them.
    [AvaloniaTest]
    public async Task Pins_are_shared_with_the_pickers_and_come_first()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        LibraryKindViewModel effects = scope.Library.Kinds[(int)LibraryKind.Effects];
        LibrarySection[] categories = [.. effects.Sections];

        scope.Library.SetPinned(effects.Entries.Single(entry => entry.Type == typeof(Saturate)), true);
        scope.Library.SetPinned(effects.Entries.Single(entry => entry.Type == typeof(Blur)), true);
        HeadlessTestHelpers.Render(3);

        var picker = new SelectLibraryItemDialogViewModel(
            TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        await HeadlessTestHelpers.WaitUntilAsync(() => picker.Items.Count > 0);
        Assert.Multiple(() =>
        {
            Assert.That(effects.Sections[0].IsPinned, Is.True);
            Assert.That(effects.Sections[0].Items.Select(entry => entry.Type), Is.EqualTo(new[] { typeof(Saturate), typeof(Blur) }),
                "In the order they were pinned.");
            Assert.That(effects.Sections.Skip(1), Is.EqualTo(categories), "They stay in their categories, whose views are kept.");
            Assert.That(scope.Headings().First(), Is.EqualTo(Strings.NewToolTab_Pinned));
            Assert.That(picker.Items.Where(item => item.IsPinned).Select(item => item.DisplayName),
                Is.EquivalentTo(effects.Sections[0].Items.Select(entry => entry.DisplayName)));
        });

        foreach (PinnableLibraryItem item in picker.Items.Where(item => item.IsPinned).ToArray())
            picker.Unpin(item);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(effects.Sections, Is.EqualTo(categories));
            Assert.That(effects.Entries.Where(entry => entry.IsPinned.Value), Is.Empty);
        });
    }

    // The name of an extension that is not installed stays, since settings sync shares the list with other computers. What
    // it brings while the library is open comes without a notice.
    [AvaloniaTest]
    public void Pinning_keeps_names_that_are_unknown_here()
    {
        Preferences.Default.Set(PinnedItemsKey, """["[Missing.Extension]:Glow"]""");
        using Scope scope = Scope.Open(LibraryKind.Effects);
        Preferences.DefaultStore.SetWithoutNotifying(PinnedItemsKey, """["[Missing.Extension]:Glow", "[Synced.Extension]:Rain"]""");

        scope.Library.SetPinned(scope.Library.Kinds[(int)LibraryKind.Effects].Entries.First(), true);

        Assert.That(JsonSerializer.Deserialize<string[]>(Preferences.Default.Get(PinnedItemsKey, "[]")),
            Has.Length.EqualTo(3).And.Contains("[Missing.Extension]:Glow").And.Contains("[Synced.Extension]:Rain"));
    }

    // An extension may register an object before how it looks.
    [AvaloniaTest]
    public void A_picture_that_is_registered_after_its_object_is_found()
    {
        using Scope scope = Scope.Open(LibraryKind.Elements);
        Type type = typeof(EditingHandleTestDrawable);
        var item = new SingleTypeLibraryItem(KnownLibraryItemFormats.EngineObject, type, "Object");
        var entry = new LibraryEntryViewModel(
            LibraryKind.Elements, LibraryItemViewModel.CreateFromLibraryItem(item), KnownLibraryItemFormats.EngineObject, type, scope.Library.Thumbnails);
        Assert.That(entry.Thumbnail, Is.Null);

        LibraryThumbnailRecipes.Register<EditingHandleTestDrawable>((_, _) => { });
        try
        {
            Assert.That(entry.Thumbnail, Is.Not.Null);
        }
        finally
        {
            LibraryThumbnailRecipes.Unregister<EditingHandleTestDrawable>();
        }
    }

    [AvaloniaTest]
    public void The_button_switches_between_tiles_and_a_list_as_in_the_pickers()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        Button button = scope.View.FindControl<Button>("ViewModeButton")!;
        Assert.That(scope.Entries().All(entry => entry.Classes.Contains("tile")), Is.True);

        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(scope.Entries().All(entry => entry.Classes.Contains("row")), Is.True);
            Assert.That(scope.Entries().All(entry => entry.Bounds.Height == 30), Is.True);
            Assert.That(ToolTip.GetTip(button), Is.EqualTo(Strings.ListView));
            Assert.That(Preferences.Default.Get(ShowTilesKey, true), Is.False);
        });

        // A picker changes it.
        Preferences.Default.Set(ShowTilesKey, true);
        HeadlessTestHelpers.Render(3);
        Assert.That(scope.Entries().All(entry => entry.Classes.Contains("tile")), Is.True);
    }

    [AvaloniaTest]
    public void The_heading_of_what_is_in_view_stays_at_the_top()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        ScrollViewer scroll = scope.Scroll();
        LibrarySectionView[] sections = [.. scroll.GetVisualDescendants().OfType<LibrarySectionView>()];

        foreach (double offset in new[] { 0d, 40, sections[1].Bounds.Y - 10, sections[1].Bounds.Y + 60 })
        {
            scroll.Offset = new Vector(0, offset);
            HeadlessTestHelpers.Render(2);
            LibrarySectionView current = sections.Last(section => section.Bounds.Y <= offset);
            Button heading = current.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("librarySectionTitle"));
            double top = heading.TranslatePoint(default, scroll)!.Value.Y;
            // The next heading pushes it out of view.
            double room = current.Bounds.Bottom - offset;
            Assert.That(top, Is.EqualTo(Math.Min(0, room - 28) + 3).Within(1), $"scrolled by {offset}");
        }
    }

    // Below a heading that stays, the entries are cut off at their top only.
    [AvaloniaTest]
    public void A_wider_pane_shows_the_entries_of_a_scrolled_category_to_its_edge()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        ScrollViewer scroll = scope.Scroll();
        LibrarySectionView section = scroll.GetVisualDescendants().OfType<LibrarySectionView>().First();
        scroll.Offset = new Vector(0, 40);
        HeadlessTestHelpers.Render(2);

        scope.Window.Width = 600;
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(scroll.Offset.Y, Is.EqualTo(40));
            Assert.That(section.Bounds.Width, Is.GreaterThan(500));
            Assert.That(section.GetVisualDescendants().OfType<ItemsRepeater>().Single().Clip!.Bounds.Right,
                Is.GreaterThanOrEqualTo(section.Bounds.Width));
        });
    }

    [AvaloniaTest]
    public async Task A_heading_opens_a_menu_that_goes_to_another_category()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        LibrarySectionView[] sections = [.. scope.Scroll().GetVisualDescendants().OfType<LibrarySectionView>()];
        Button heading = sections[0].GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("librarySectionTitle"));

        HeadlessTestHelpers.Click(heading);
        HeadlessTestHelpers.Render(3);
        var menu = (FAMenuFlyoutPresenter)scope.Window.OpenedPopups.Single(popup => popup.Child is FAMenuFlyoutPresenter).Child!;
        FARadioMenuFlyoutItem[] items = [.. menu.Items.OfType<FARadioMenuFlyoutItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(item => item.Text), Is.EqualTo(sections.Select(section => section.Section!.Title)));
            Assert.That(items.Single(item => item.IsChecked).Text, Is.EqualTo(sections[0].Section!.Title));
        });

        HeadlessTestHelpers.Click(items[3]);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Math.Abs(scope.Scroll().Offset.Y - sections[3].Bounds.Y) < 1;
        }, message: "The menu did not scroll to the category.");
    }

    [AvaloniaTest]
    public void Tab_goes_to_the_entries_as_a_whole_and_the_arrows_between_them()
    {
        using Scope scope = Scope.Open(LibraryKind.Elements);
        scope.View.FindControl<TextBox>("SearchBox")!.Focus(NavigationMethod.Tab);

        scope.Press(Key.Tab, PhysicalKey.Tab);
        Assert.That(scope.Focused, Is.SameAs(scope.View.FindControl<Button>("ViewModeButton")));
        scope.Press(Key.Tab, PhysicalKey.Tab);
        Assert.That(scope.Focused, Is.InstanceOf<TabStripItem>());
        scope.Press(Key.Tab, PhysicalKey.Tab);

        LibraryEntryControl[] entries = [.. scope.Entries()];
        Assert.That(scope.Focused, Is.SameAs(entries[0]));
        scope.Press(Key.Right, PhysicalKey.ArrowRight);
        Assert.That(scope.Focused, Is.SameAs(entries[1]));
        scope.Press(Key.Down, PhysicalKey.ArrowDown);
        Assert.That(((Control)scope.Focused!).TranslatePoint(default, scope.View)!.Value.Y,
            Is.GreaterThan(entries[1].TranslatePoint(default, scope.View)!.Value.Y));
        Assert.That(scope.Library.SelectedKind.Value, Is.EqualTo(LibraryKind.Elements), "The arrows do not switch the tab.");
    }

    // A click leaves the focus on an entry, which would otherwise go on playing.
    [AvaloniaTest]
    public void An_entry_plays_under_the_pointer_or_the_keyboard()
    {
        using Scope scope = Scope.Open(LibraryKind.Elements);
        LibraryEntryControl entry = scope.Entries().First();
        AvaPoint point = entry.TranslatePoint(new AvaPoint(20, 30), scope.Window)!.Value;

        scope.Window.MouseMove(point);
        HeadlessTestHelpers.Render();
        Assert.That(entry.IsPlaying, Is.True);
        scope.Window.MouseDown(point, MouseButton.Left);
        scope.Window.MouseUp(point, MouseButton.Left);
        scope.Window.MouseMove(new AvaPoint(1, 1));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsFocused, Is.True);
            Assert.That(entry.IsPlaying, Is.False);
        });

        entry.Focus(NavigationMethod.Tab);
        scope.View.FindControl<TextBox>("SearchBox")!.Focus();
        entry.Focus(NavigationMethod.Tab);
        Assert.That(entry.IsPlaying, Is.True);
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public void A_search_looks_through_every_tab_and_starts_at_the_top_for_every_text()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        TextBox box = scope.View.FindControl<TextBox>("SearchBox")!;
        var page = scope.View.FindControl<ContentControl>("SearchPage")!;
        Assert.That(page.Content, Is.Null, "Without a search its page would keep the preview drawing for its pictures.");

        box.Text = "a";
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(scope.Library.SearchResults.Select(section => section.Title), Is.EquivalentTo(
                new[] { Strings.Library_Elements, GraphicsStrings.Effects, Strings.Library_Transitions, Strings.Audio, Strings.Easings }));
            Assert.That(scope.View.FindControl<Border>("Tabs")!.IsVisible, Is.False);
            Assert.That(scope.View.FindControl<Button>("ClearButton")!.IsVisible, Is.True);
        });

        ScrollViewer results = page.GetVisualDescendants().OfType<ScrollViewer>().First();
        results.Offset = new Vector(0, 300);
        HeadlessTestHelpers.Render(2);
        Assert.That(results.Offset.Y, Is.EqualTo(300));
        box.Text = "ea";
        HeadlessTestHelpers.Render(3);
        Assert.That(results.Offset.Y, Is.Zero);

        // The kind with the best match comes first.
        box.Text = "Cube";
        HeadlessTestHelpers.Render(3);
        Assert.That(scope.Library.SearchResults[0].Title, Is.EqualTo(Strings.Library_Elements));

        box.Focus();
        scope.Press(Key.Escape, PhysicalKey.Escape);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Is.Empty);
            Assert.That(page.Content, Is.Null);
            Assert.That(scope.View.FindControl<Border>("Tabs")!.IsVisible, Is.True);
        });
    }

    [AvaloniaTest, SetUICulture("en-US")]
    [TestCase(false)]
    [TestCase(true)]
    public void A_search_without_results_offers_the_store_where_there_is_one(bool hasStore)
    {
        var store = new Store();
        using Scope scope = Scope.Open(LibraryKind.Effects, hasStore ? store : null);

        scope.View.FindControl<TextBox>("SearchBox")!.Text = " no such thing ";
        HeadlessTestHelpers.Render(3);

        EmptyState empty = scope.View.FindControl<EmptyState>("NoResults")!;
        Button find = scope.View.FindControl<Button>("FindExtensionsButton")!;
        Assert.Multiple(() =>
        {
            Assert.That(empty.IsEffectivelyVisible, Is.True);
            Assert.That(empty.Title, Is.EqualTo("Nothing matches \"no such thing\""));
            Assert.That(find.IsVisible, Is.EqualTo(hasStore));
        });

        if (hasStore)
        {
            HeadlessTestHelpers.Click(find);
            Assert.That(store.Keyword, Is.EqualTo("no such thing"));
        }

        scope.View.FindControl<TextBox>("SearchBox")!.Text = "Blur";
        HeadlessTestHelpers.Render(3);
        Assert.That(empty.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void A_hidden_tab_leaves_the_row_and_the_search()
    {
        using Scope scope = Scope.Open(LibraryKind.Elements);
        scope.Library.SearchText.Value = GraphicsStrings.RectShape;
        Assert.That(scope.Library.SearchResults.Select(section => section.Title), Does.Contain(Strings.Library_Elements));

        scope.Library.LibraryTabDisplayModes["Library"] = LibraryTabDisplayMode.Hide;
        Assert.That(scope.Library.SearchResults.Select(section => section.Title), Does.Not.Contain(Strings.Library_Elements));
        scope.Library.SearchText.Value = string.Empty;
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Library.SelectedKind.Value, Is.EqualTo(LibraryKind.Effects), "The first tab that is there takes its place.");
            Assert.That(scope.View.FindControl<TabStrip>("tabStrip")!.Items.OfType<TabStripItem>().First().IsVisible, Is.False);
        });
    }

    // The families of easings are rows, and the ways to use one are columns; a list has their names.
    [AvaloniaTest, SetUICulture("en-US")]
    public void The_easings_are_a_table_with_their_names_beside_it()
    {
        using Scope scope = Scope.Open(LibraryKind.Easings);
        string?[] texts = [.. scope.Scroll().GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text)];
        LibraryEntryControl[] cells = [.. scope.Entries().Where(entry => entry.Classes.Contains("cell"))];

        Assert.Multiple(() =>
        {
            Assert.That(texts, Is.SupersetOf(new[] { "Linear", "Ease in", "Ease out", "Ease in-out", "Sine", "Cubic", "Bounce" }));
            Assert.That(cells, Has.Length.EqualTo(30));
            Assert.That(cells.GroupBy(cell => cell.TranslatePoint(default, scope.View)!.Value.X), Has.Exactly(3).Items);
        });

        scope.Library.ToggleShowTiles();
        HeadlessTestHelpers.Render(3);
        TextBlock[] names = [.. scope.Entries().Select(entry => entry.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "PART_Name"))];
        Assert.Multiple(() =>
        {
            Assert.That(names.Select(name => name.Text), Does.Contain("Sine Ease in").And.Contains("Exponential Ease in-out"));
            // They differ at their ends.
            Assert.That(names.Where(name => name.TextLayout.TextLines.Any(line => line.HasCollapsed)).Select(name => name.Text), Is.Empty);
        });
    }

    // The entries stay while the tab is open, and must not keep the controls that showed them before.
    [AvaloniaTest]
    public async Task The_controls_of_the_last_look_are_let_go()
    {
        using Scope scope = Scope.Open(LibraryKind.Effects);
        WeakReference tile = LastEntry(scope);

        scope.Library.ToggleShowTiles();
        HeadlessTestHelpers.Render(3);

        Assert.That(await ClosedToolTabReleaseTests.IsCollectedAsync(tile), Is.True);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference LastEntry(Scope scope) => new(scope.Entries().Last());
    }

    // The preview draws a frame of its own for the pictures of effects and transitions.
    [AvaloniaTest, SetUICulture("en-US")]
    public async Task A_search_holds_the_preview_while_it_finds_what_is_shown_on_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"library-search-{Guid.NewGuid():N}");
        using Scope scope = Scope.Open(LibraryKind.Easings, editor);
        PlayerViewModel player = editor.Player;
        int others = player.CleanPreviewConsumerCount;

        Search(nameof(Blur));
        Assert.That(player.CleanPreviewConsumerCount, Is.EqualTo(others + 1));
        Search("Quadratic");
        Assert.Multiple(() =>
        {
            Assert.That(scope.Library.SearchResults.Select(section => section.IsEasings), Is.EqualTo(new[] { true }));
            Assert.That(player.CleanPreviewConsumerCount, Is.EqualTo(others));
        });

        void Search(string text)
        {
            scope.Library.SearchText.Value = text;
            HeadlessTestHelpers.Render(3);
        }
    }

    private sealed class Store : IExtensionFinder, IServiceProvider
    {
        public string? Keyword { get; private set; }

        public void Find(string keyword) => Keyword = keyword;

        public object? GetService(Type serviceType) => serviceType == typeof(IExtensionFinder) ? this : null;

        public string? FindInstalledName(string packageId) => throw new NotSupportedException();

        public Task<string?> FindNameAsync(string packageId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Show(string packageId) => throw new NotSupportedException();

        public void CheckForUpdates() => throw new NotSupportedException();
    }

    private sealed class Scope : IDisposable
    {
        private readonly ControlHost _host;

        private Scope(LibraryKind kind, IServiceProvider? editor)
        {
            Library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig, editor);
            Library.SelectedKind.Value = kind;
            View = new LibraryTabView { DataContext = Library };
            _host = new ControlHost(View, 375, 420);
            HeadlessTestHelpers.Render(3);
        }

        public LibraryTabViewModel Library { get; }

        public LibraryTabView View { get; }

        public Window Window => _host.Window;

        public object? Focused => Window.FocusManager?.GetFocusedElement();

        public static Scope Open(LibraryKind kind, IServiceProvider? editor = null) => new(kind, editor);

        public ScrollViewer Scroll()
            => View.GetVisualDescendants().OfType<LibraryPage>().Single(page => page.IsEffectivelyVisible).GetVisualDescendants().OfType<ScrollViewer>().First();

        // In reading order.
        public IEnumerable<LibraryEntryControl> Entries()
            => Scroll().GetVisualDescendants().OfType<LibraryEntryControl>()
                .Where(entry => entry.IsEffectivelyVisible && entry.TranslatePoint(default, View) is { X: >= 0 })
                .OrderBy(entry => entry.TranslatePoint(default, View)!.Value.Y)
                .ThenBy(entry => entry.TranslatePoint(default, View)!.Value.X);

        public IEnumerable<string?> Headings()
            => Scroll().GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("librarySectionTitle"))
                .Select(button => button.GetVisualDescendants().OfType<TextBlock>().First().Text);

        public void Press(Key key, PhysicalKey physical)
        {
            Window.KeyPress(key, RawInputModifiers.None, physical, null);
            Window.KeyRelease(key, RawInputModifiers.None, physical, null);
            HeadlessTestHelpers.Render();
        }

        public void Dispose()
        {
            _host.Dispose();
            Library.Dispose();
        }
    }
}
