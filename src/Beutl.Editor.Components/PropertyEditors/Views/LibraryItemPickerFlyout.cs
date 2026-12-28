using Avalonia;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal sealed class LibraryItemPickerFlyout(ILibraryItemPickerViewModel viewModel)
    : ConfirmablePickerFlyout<LibraryItemPickerFlyout, LibraryItemPickerFlyoutPresenter>
{
    private readonly ILibraryItemPickerViewModel _viewModel = viewModel;

    protected override LibraryItemPickerFlyoutPresenter CreatePickerPresenter()
    {
        var pfp = new LibraryItemPickerFlyoutPresenter();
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

    protected override void FlushPendingSearch() => _viewModel.FlushSearch();

    protected override bool CanConfirm() => Popup.Child is LibraryItemPickerFlyoutPresenter pfp && pfp.HighlightMatch();

    protected override bool ShouldShowConfirmationButtons() => false;
}
