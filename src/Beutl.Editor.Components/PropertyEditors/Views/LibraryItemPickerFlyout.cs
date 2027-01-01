using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal sealed class LibraryItemPickerFlyout(ILibraryItemPickerViewModel viewModel)
    : ConfirmablePickerFlyout<LibraryItemPickerFlyout, LibraryItemPickerFlyoutPresenter>
{
    // From the corner of the picker to the middle of its first tile, which is on the first row of the list too.
    private const double FirstItemX = 62;
    private const double FirstItemY = 66;

    // Two rows of tiles.
    private const double MinHeight = 236;

    private const double ScreenMargin = 8;

    private readonly ILibraryItemPickerViewModel _viewModel = viewModel;

    // What the picker is for. The search field takes the place of the title, so only a screen reader says it.
    public string? Title { get; init; }

    // For a quick choice in the middle of an edit, which a click elsewhere cancels as it does a menu.
    public bool ClosesOnClickOutside { get; init; }

    // Opens with the first item under the pointer, so that taking it needs one click and no move.
    public bool PutsFirstItemAtPointer { get; init; }

    protected override LibraryItemPickerFlyoutPresenter CreatePickerPresenter()
    {
        var pfp = new LibraryItemPickerFlyoutPresenter();
        if (Title != null)
            AutomationProperties.SetName(pfp, Title);
        pfp.HasSections = _viewModel.HasSections;
        pfp.ShowAll = _viewModel.ShowAll.Value;
        pfp.CanShowAll = _viewModel.CanShowAll;
        if (_viewModel is ILutLibraryFolderPicker folderPicker)
        {
            pfp.CanAddFolder = true;
            pfp.AddFolderClicked += () => _ = folderPicker.AddFolderAsync();
        }
        pfp.ShowReferencesTab = _viewModel.HasReferencesTab;
        if (_viewModel.ShowsOnlyReferences)
            pfp.ShowReferences = true;
        pfp.ReferenceItems = _viewModel.ReferenceItems;
        pfp.HasPictures = _viewModel.HasPictures;
        pfp.CanShowTiles = _viewModel.HasThumbnails;
        pfp.ShowTiles = _viewModel.ShowTiles.Value;
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.ShowTilesProperty)
            .Subscribe(v => _viewModel.ShowTiles.Value = v);
        // Set after ShowReferences, which clears the presenter's selection.
        SearchablePickerFlyout.Connect(pfp, _viewModel);
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.ShowAllProperty)
            .Subscribe(v => _viewModel.ShowAll.Value = v);
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.SearchTextProperty)
            .Subscribe(v => pfp.NoResultsText = string.Format(CultureInfo.CurrentCulture, Strings.Library_NoResults, v?.Trim()));
        pfp.ItemClicked += ConfirmSelection;
        _viewModel.IsBusy.ObserveOnUIDispatcher()
            .Subscribe(v => pfp.IsBusy = v);
        return pfp;
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        Popup.IsLightDismissEnabled = ClosesOnClickOutside;
        if (PutsFirstItemAtPointer)
            PlaceAtPointer(inOverlay: false);
    }

    protected override void OnOpened()
    {
        // Only an open popup tells whether it lies in the window of its target, which leaves it less room.
        if (PutsFirstItemAtPointer && Popup.IsUsingOverlayLayer)
        {
            PlaceAtPointer(inOverlay: true);
            Popup.VerticalOffset = VerticalOffset;
        }

        base.OnOpened();
    }

    // With little room below the pointer the picker is less high, as it would open above otherwise, away from the pointer.
    // With hardly any, it does.
    private void PlaceAtPointer(bool inOverlay)
    {
        double height = PointerRoom.Find(Target!, inOverlay) is { } room
            ? room.Below + FirstItemY - ScreenMargin
            : double.PositiveInfinity;
        bool opensBelow = height >= MinHeight;
        ((LibraryItemPickerFlyoutPresenter)Popup.Child!).MaxHeight = opensBelow ? height : double.PositiveInfinity;
        HorizontalOffset = -FirstItemX;
        VerticalOffset = opensBelow ? -FirstItemY : 0;
    }

    protected override void FlushPendingSearch() => _viewModel.FlushSearch();

    protected override bool CanConfirm() => Popup.Child is LibraryItemPickerFlyoutPresenter pfp && pfp.HighlightMatch();

    protected override bool ShouldShowConfirmationButtons() => false;
}
