using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Services;
using Beutl.Testing.Headless;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SelectLibraryItemSearchTests
{
    [AvaloniaTest]
    public async Task A_preferred_catalog_completion_cannot_append_to_newer_ShowAll_results()
    {
        var preferred = CreateCompletion();
        var all = CreateCompletion();
        var viewModel = CreateViewModel(preferred.Task, all.Task);
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        Task preferredSearch = viewModel.SearchTask;
        viewModel.ShowAll.Value = true;
        Dispatcher.UIThread.RunJobs();
        Task allSearch = viewModel.SearchTask;
        Assert.That(allSearch, Is.Not.SameAs(preferredSearch));

        all.SetResult([CreateItem(typeof(EllipseShape), "All catalog")]);
        await allSearch.WaitAsync(TestLimits.Hang);
        preferred.SetResult([CreateItem(typeof(RectShape), "Preferred catalog")]);
        await preferredSearch.WaitAsync(TestLimits.Hang);
        Dispatcher.UIThread.RunJobs();

        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "All catalog" }));
    }

    [AvaloniaTest]
    public async Task A_ShowAll_completion_cannot_append_after_switching_back_to_preferred_results()
    {
        var preferred = CreateCompletion();
        var all = CreateCompletion();
        var viewModel = CreateViewModel(preferred.Task, all.Task);
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        Task initialSearch = viewModel.SearchTask;
        viewModel.ShowAll.Value = true;
        Dispatcher.UIThread.RunJobs();
        Task allSearch = viewModel.SearchTask;
        viewModel.ShowAll.Value = false;
        Dispatcher.UIThread.RunJobs();
        Task latestSearch = viewModel.SearchTask;
        Assert.That(latestSearch, Is.Not.SameAs(initialSearch));

        preferred.SetResult([CreateItem(typeof(RectShape), "Preferred catalog")]);
        await latestSearch.WaitAsync(TestLimits.Hang);
        await initialSearch.WaitAsync(TestLimits.Hang);
        all.SetResult([CreateItem(typeof(EllipseShape), "All catalog")]);
        await allSearch.WaitAsync(TestLimits.Hang);
        Dispatcher.UIThread.RunJobs();

        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Preferred catalog" }));
    }

    [AvaloniaTest]
    public async Task Repeated_switches_waiting_for_the_same_catalog_publish_each_item_once()
    {
        var preferred = CreateCompletion();
        var all = CreateCompletion();
        var viewModel = CreateViewModel(preferred.Task, all.Task);
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        var searches = new List<Task> { viewModel.SearchTask };
        viewModel.ShowAll.Value = true;
        Dispatcher.UIThread.RunJobs();
        searches.Add(viewModel.SearchTask);
        viewModel.ShowAll.Value = false;
        Dispatcher.UIThread.RunJobs();
        searches.Add(viewModel.SearchTask);
        viewModel.ShowAll.Value = true;
        Dispatcher.UIThread.RunJobs();
        searches.Add(viewModel.SearchTask);
        Assert.That(searches.Distinct().Count(), Is.EqualTo(4));

        preferred.SetResult([CreateItem(typeof(RectShape), "Preferred catalog")]);
        all.SetResult([CreateItem(typeof(EllipseShape), "All catalog")]);
        await Task.WhenAll(searches).WaitAsync(TestLimits.Hang);
        Dispatcher.UIThread.RunJobs();

        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "All catalog" }));
    }

    [AvaloniaTest]
    public async Task Cached_catalog_refreshes_keep_one_current_set_of_items()
    {
        var viewModel = CreateViewModel(
            Task.FromResult(new[] { CreateItem(typeof(RectShape), "Preferred catalog") }),
            Task.FromResult(new[] { CreateItem(typeof(EllipseShape), "All catalog") }));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Preferred catalog" }));

        viewModel.ShowAll.Value = true;
        Dispatcher.UIThread.RunJobs();
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "All catalog" }));

        viewModel.ShowAll.Value = false;
        Dispatcher.UIThread.RunJobs();
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Preferred catalog" }));
    }

    [AvaloniaTest]
    public async Task A_search_of_two_words_lists_only_what_has_both()
    {
        Task<PinnableLibraryItem[]> catalog = Task.FromResult(new[]
        {
            CreateItem(typeof(RectShape), "Shape"),
            CreateItem(typeof(EllipseShape), "Ellipse", "A rounded shape"),
        });
        var picker = CreateViewModel(catalog, catalog);
        using var showAll = picker.ShowAll;
        using var searchText = picker.SearchText;
        await picker.SearchTask;

        picker.SearchText.Value = "rounded shape";
        picker.FlushSearch();

        Assert.That(picker.Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "Ellipse" }));
    }

    [AvaloniaTest]
    public async Task A_pin_survives_reopening_and_sorts_before_a_higher_scoring_result()
    {
        const string key = "LibraryService.PinnedItems";
        string savedPins = Preferences.Default.Get(key, "[]");
        try
        {
            Preferences.Default.Set(key, "[]");
            Task<PinnableLibraryItem[]> catalog = Task.FromResult(new[]
            {
                CreateItem(typeof(RectShape), "Shape"),
                CreateItem(typeof(EllipseShape), "Ellipse", "A rounded shape"),
            });
            var first = CreateViewModel(catalog, catalog);
            using var firstShowAll = first.ShowAll;
            using var firstSearchText = first.SearchText;
            await first.SearchTask;
            first.SearchText.Value = "Shape";
            first.FlushSearch();
            Assert.That(first.Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "Shape", "Ellipse" }));

            first.Pin(first.Items[1]);
            Assert.That(first.Items[0].IsPinned, Is.True);
            Assert.That(first.Items[0].DisplayName, Is.EqualTo("Ellipse"));

            var reopened = CreateViewModel(catalog, catalog);
            using var reopenedShowAll = reopened.ShowAll;
            using var reopenedSearchText = reopened.SearchText;
            await reopened.SearchTask;
            reopened.SearchText.Value = "Shape";
            reopened.FlushSearch();
            Assert.That(reopened.Items[0].IsPinned, Is.True);
            Assert.That(reopened.Items[0].DisplayName, Is.EqualTo("Ellipse"));

            reopened.Unpin(reopened.Items[0]);
            Assert.That(reopened.Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "Shape", "Ellipse" }));
            Assert.That(Preferences.Default.Get(key, "[]"), Is.EqualTo("[]"));
        }
        finally
        {
            Preferences.Default.Set(key, savedPins);
        }
    }

    // Settings sync (#5190) shares the list between environments. A pin of a type that is not loaded here, such as one
    // of an extension installed only on another PC, must stay in the list this picker saves, in its place: without it
    // the next sync would unpin the item everywhere.
    [AvaloniaTest]
    public async Task A_pin_of_a_type_that_is_not_loaded_stays_in_the_saved_list()
    {
        const string key = "LibraryService.PinnedItems";
        const string notLoaded = "[Not.Installed.Extension]Not.Installed.Extension:GlowEffect";
        string rect = TypeFormat.ToString(typeof(RectShape));
        string ellipse = TypeFormat.ToString(typeof(EllipseShape));
        string savedPins = Preferences.Default.Get(key, "[]");
        try
        {
            Preferences.Default.Set(key, JsonSerializer.Serialize(new[] { rect, notLoaded }));
            Task<PinnableLibraryItem[]> catalog = Task.FromResult(new[]
            {
                CreateItem(typeof(RectShape), "Rectangle"),
                CreateItem(typeof(EllipseShape), "Ellipse"),
            });
            var picker = CreateViewModel(catalog, catalog);
            using var showAll = picker.ShowAll;
            using var searchText = picker.SearchText;
            await picker.SearchTask;
            Assert.That(picker.Items.Select(item => (item.DisplayName, item.IsPinned)),
                Is.EqualTo(new[] { ("Rectangle", true), ("Ellipse", false) }));

            picker.Pin(picker.Items.Single(item => item.DisplayName == "Ellipse"));
            Assert.That(SavedPins(), Is.EqualTo(new[] { rect, notLoaded, ellipse }));

            picker.Unpin(picker.Items.Single(item => item.DisplayName == "Rectangle"));
            Assert.That(SavedPins(), Is.EqualTo(new[] { notLoaded, ellipse }));

            var reopened = CreateViewModel(catalog, catalog);
            using var reopenedShowAll = reopened.ShowAll;
            using var reopenedSearchText = reopened.SearchText;
            await reopened.SearchTask;
            reopened.Unpin(reopened.Items.Single(item => item.DisplayName == "Ellipse"));
            Assert.That(SavedPins(), Is.EqualTo(new[] { notLoaded }));
        }
        finally
        {
            Preferences.Default.Set(key, savedPins);
        }

        static string[] SavedPins() => JsonSerializer.Deserialize<string[]>(Preferences.Default.Get(key, "[]"))!;
    }

    // The editor creates the chosen type with its parameterless constructor.
    [AvaloniaTest]
    public async Task Show_all_lists_only_types_the_editor_can_create()
    {
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, "Beutl.HeadlessUITests.PickerProbe", typeof(ILibraryPickerProbe));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;

        PinnableLibraryItem[] items = await viewModel.LoadAllItems().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(
            items.Select(i => i.UserData).OfType<SingleTypeLibraryItem>().Select(i => i.ImplementationType),
            Is.EquivalentTo(new[] { typeof(ConstructibleLibraryPickerProbe), typeof(ValueLibraryPickerProbe) }));
    }

    // A native popup placed at the pointer keeps the size it opened with.
    [AvaloniaTest]
    public async Task Searching_and_switching_the_view_keep_the_size_of_the_picker()
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        var flyout = new LibraryItemPickerFlyout(viewModel);
        try
        {
            window.Show();
            flyout.ShowAt(host, true);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(2);
            var presenter = (LibraryItemPickerFlyoutPresenter)flyout.Popup.Child!;
            Avalonia.Size size = presenter.Bounds.Size;

            presenter.SearchText = viewModel.Items[0].DisplayName;
            viewModel.FlushSearch();
            HeadlessTestHelpers.Render(2);
            Assert.That(presenter.Bounds.Size, Is.EqualTo(size));

            presenter.ShowTiles = !presenter.ShowTiles;
            HeadlessTestHelpers.Render(2);
            Assert.That(presenter.Bounds.Size, Is.EqualTo(size));
        }
        finally
        {
            flyout.Hide();
            window.Close();
        }
    }

    // Ctrl+F, a search word, Down and Enter pick the search result Down highlighted. The app styles every TextBox to
    // move the focus away on Enter (TestApp.axaml does too), which must not swallow the Enter that confirms the picker.
    [AvaloniaTest]
    public async Task Enter_in_the_search_box_picks_the_result_selected_with_Down()
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            var presenter = window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
            HeadlessCapture.SaveIfRequested(presenter, nameof(SelectLibraryItemSearchTests), "catalog");
            string word = viewModel.Items[^1].DisplayName;
            int unfiltered = viewModel.Items.Count;

            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();
            window.KeyTextInput(word);
            // The ranking decides which result comes first, so wait only until the list is filtered by the word.
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.SearchText.Value == word
                && viewModel.Items.Count < unfiltered && viewModel.Items.Any(i => i.DisplayName == word));
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(2);
            HeadlessCapture.SaveIfRequested(presenter, nameof(SelectLibraryItemSearchTests), "search-results");
            PinnableLibraryItem first = viewModel.Items[0];

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            HeadlessTestHelpers.Render();
            Assert.That(presenter.SelectedItem, Is.SameAs(first));

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            HeadlessTestHelpers.Render();

            object? result = await picked.WaitAsync(TestLimits.Hang);
            Assert.That(result, Is.EqualTo(((SingleTypeLibraryItem)first.UserData).ImplementationType));
        }
        finally
        {
            window.Close();
        }
    }

    private static void Press(Window window, Key key, PhysicalKey physical, string? text)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, text);
        window.KeyRelease(key, RawInputModifiers.None, physical, text);
    }

    // The search applies after a 100 ms pause, so nothing here may wait between typing and the key that acts on it.
    [AvaloniaTest]
    public async Task Down_and_Enter_right_after_typing_pick_from_the_results_for_the_typed_text()
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            PinnableLibraryItem firstOfAll = viewModel.Items[0];
            string word = viewModel.Items[^1].DisplayName;
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();

            window.KeyTextInput(word);
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");

            object? result = await picked.WaitAsync(TestLimits.Hang);
            await viewModel.SearchTask;
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Items[0], Is.Not.SameAs(firstOfAll));
                Assert.That(result, Is.EqualTo(((SingleTypeLibraryItem)viewModel.Items[0].UserData).ImplementationType));
                Assert.That(viewModel.Items.Any(item => item.DisplayName == word), Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Enter_right_after_typing_picks_the_best_match_and_not_what_the_old_list_had_selected()
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            string word = viewModel.Items[^1].DisplayName;
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            PinnableLibraryItem? old = viewModel.SelectedItem.Value;
            Assert.That(old, Is.Not.Null);

            window.KeyTextInput(word);
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");

            object? result = await picked.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Items[0], Is.Not.SameAs(old));
                Assert.That(result, Is.EqualTo(((SingleTypeLibraryItem)viewModel.Items[0].UserData).ImplementationType));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Neither the field nor the list says which item Enter would take.
    [AvaloniaTest]
    [TestCase("")]
    [TestCase("no such effect")]
    public async Task Enter_without_an_item_to_take_leaves_the_picker_open(string text)
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            var presenter = window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
            TextBlock noResults = presenter.GetVisualDescendants().OfType<TextBlock>().Single(message => message.Name == "PART_NoResultsTextBlock");

            window.KeyTextInput(text);
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            HeadlessTestHelpers.Render();

            Assert.That(picked.IsCompleted, Is.False);
            Assert.That(noResults.IsEffectivelyVisible, Is.EqualTo(text.Length > 0));

            // The first Escape clears the search, if there is one, and the next one closes the picker.
            Press(window, Key.Escape, PhysicalKey.Escape, null);
            Assert.That(presenter.SearchText, Is.Null.Or.Empty);
            Assert.That(picked.IsCompleted, Is.EqualTo(text.Length == 0));
            if (text.Length > 0)
                Press(window, Key.Escape, PhysicalKey.Escape, null);

            Assert.That(await picked.WaitAsync(TestLimits.Hang), Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    // The pause ending after a key already applied the text must not rebuild the list and drop the selection.
    [AvaloniaTest]
    public async Task The_pause_ending_after_Down_keeps_the_selection()
    {
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 320, Height = 480 };
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            string word = viewModel.Items[^1].DisplayName;
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();

            window.KeyTextInput(word);
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            PinnableLibraryItem? selected = viewModel.SelectedItem.Value;
            Assert.That(selected, Is.Not.Null);
            await Task.Delay(300);
            HeadlessTestHelpers.Settle();

            Assert.That(viewModel.SelectedItem.Value, Is.SameAs(selected));
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Assert.That(await picked.WaitAsync(TestLimits.Hang),
                Is.EqualTo(((SingleTypeLibraryItem)selected!.UserData).ImplementationType));
        }
        finally
        {
            window.Close();
        }
    }

    // ShowAll searches right away, so the text it searched for is the one a later key compares with.
    [AvaloniaTest]
    public async Task Going_back_to_the_earlier_text_after_ShowAll_searched_for_another_finds_it_again()
    {
        PinnableLibraryItem[] items = [CreateItem(typeof(RectShape), "Rectangle"), CreateItem(typeof(EllipseShape), "Ellipse")];
        var viewModel = CreateViewModel(Task.FromResult(items), Task.FromResult(items));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        await viewModel.SearchTask;
        viewModel.SearchText.Value = "Rectangle";
        viewModel.FlushSearch();
        await viewModel.SearchTask;

        viewModel.SearchText.Value = "Ellipse";
        viewModel.ShowAll.Value = true;
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Ellipse" }));

        viewModel.SearchText.Value = "Rectangle";
        viewModel.FlushSearch();
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();

        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Rectangle" }));
    }

    // The search reads the text once the catalog has loaded, which can be newer than the text that started it.
    [AvaloniaTest]
    public async Task Going_back_to_the_text_a_search_started_with_after_it_found_a_newer_one_finds_it_again()
    {
        var preferred = CreateCompletion();
        var viewModel = CreateViewModel(preferred.Task, Task.FromResult<PinnableLibraryItem[]>([]));
        using var showAll = viewModel.ShowAll;
        using var searchText = viewModel.SearchText;
        viewModel.SearchText.Value = "Rectangle";
        viewModel.FlushSearch();
        Task search = viewModel.SearchTask;
        viewModel.SearchText.Value = "Ellipse";

        preferred.SetResult([CreateItem(typeof(RectShape), "Rectangle"), CreateItem(typeof(EllipseShape), "Ellipse")]);
        await search.WaitAsync(TestLimits.Hang);
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Ellipse" }));

        viewModel.SearchText.Value = "Rectangle";
        viewModel.FlushSearch();
        await viewModel.SearchTask;
        Dispatcher.UIThread.RunJobs();

        Assert.That(viewModel.Items.Select(i => i.DisplayName), Is.EqualTo(new[] { "Rectangle" }));
    }

    private static SelectLibraryItemDialogViewModel CreateViewModel(
        Task<PinnableLibraryItem[]> preferred, Task<PinnableLibraryItem[]> all)
    {
        Assert.That(TestShell.Library.GetTypesFromFormat(KnownLibraryItemFormats.Drawable), Is.Not.Empty);
        return new SelectLibraryItemDialogViewModel(TestShell.FontManager, TestShell.Library, KnownLibraryItemFormats.Drawable, typeof(Drawable), preferred, all);
    }

    private static TaskCompletionSource<PinnableLibraryItem[]> CreateCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static PinnableLibraryItem CreateItem(Type type, string displayName, string? description = null)
    {
        var item = new SingleTypeLibraryItem(KnownLibraryItemFormats.Drawable, type, displayName, description);
        return new PinnableLibraryItem(displayName, false, item, description);
    }
}

public interface ILibraryPickerProbe
{
}

public sealed class ConstructibleLibraryPickerProbe : ILibraryPickerProbe
{
}

public sealed class NonConstructibleLibraryPickerProbe(int value) : ILibraryPickerProbe
{
    public int Value { get; } = value;
}

public struct ValueLibraryPickerProbe : ILibraryPickerProbe
{
}
