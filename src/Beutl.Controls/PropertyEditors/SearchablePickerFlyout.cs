using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace Beutl.Controls.PropertyEditors;

// Picks an item of an ISearchablePickerViewModel. A click on an item or Enter confirms it, and Escape cancels even while
// something is searched for.
public sealed class SearchablePickerFlyout(ISearchablePickerViewModel viewModel)
    : ConfirmablePickerFlyout<SearchablePickerFlyout, LibraryItemPickerFlyoutPresenter>
{
    // The key of the presenter's ControlTheme, which lays out the items.
    public string PresenterThemeKey { get; init; } = "SearchablePickerFlyoutPresenter";

    // Shown in place of the list when a search matches nothing.
    public string? NoResultsText { get; init; }

    // Sets up the presenter before it takes the items, as the font picker gives it the fonts its items draw in.
    internal Action<Control>? PreparePresenter { get; init; }

    protected override LibraryItemPickerFlyoutPresenter CreatePickerPresenter()
    {
        var pfp = new LibraryItemPickerFlyoutPresenter
        {
            NoResultsText = NoResultsText,
            // Every item is listed, so ShowAll would have nothing to add.
            CanShowAll = false
        };

        PreparePresenter?.Invoke(pfp);

        Connect(pfp, viewModel);
        pfp.ItemClicked += ConfirmSelection;
        pfp.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // The search box would otherwise only clear the search.
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Hide();
            }
        }, RoutingStrategies.Tunnel);

        return pfp;
    }

    protected override void FlushPendingSearch() => viewModel.FlushSearch();

    protected override bool ShouldShowConfirmationButtons() => false;

    // Ties a presenter to a picker's view model: the pins, the items, the selection both ways and the search text.
    internal static void Connect(LibraryItemPickerFlyoutPresenter pfp, ISearchablePickerViewModel viewModel)
    {
        pfp.Pinned += viewModel.Pin;
        pfp.Unpinned += viewModel.Unpin;
        pfp.Items = viewModel.Items;
        pfp.SelectedItem = viewModel.SelectedItem.Value;
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.SelectedItemProperty)
            .Subscribe(v => viewModel.SelectedItem.Value = v);
        // A search highlights its best match, so the selection also flows from the view model.
        viewModel.SelectedItem.Subscribe(v => pfp.SelectedItem = v);
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.SearchTextProperty)
            .Subscribe(v => viewModel.SearchText.Value = v);
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        if (Popup.Child is LibraryItemPickerFlyoutPresenter pfp)
        {
            pfp.Theme = Popup.FindResource(PresenterThemeKey) as ControlTheme;
        }
    }
}
