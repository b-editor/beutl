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
        pfp.Categories = _viewModel.Categories;
        pfp.SelectedCategoryIndex = _viewModel.SelectedCategoryIndex.Value;
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.SelectedCategoryIndexProperty)
            .Subscribe(v => _viewModel.SelectedCategoryIndex.Value = v);
        _viewModel.SelectedCategoryIndex.Skip(1)
            .Subscribe(v => pfp.SelectedCategoryIndex = v);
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
        pfp.CanShowTiles = _viewModel.HasThumbnails;
        pfp.ShowTiles = _viewModel.ShowTiles.Value;
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.ShowTilesProperty)
            .Subscribe(v => _viewModel.ShowTiles.Value = v);
        // Set after ShowReferences, which clears the presenter's selection.
        SearchablePickerFlyout.Connect(pfp, _viewModel);
        pfp.GetObservable(LibraryItemPickerFlyoutPresenter.ShowAllProperty)
            .Subscribe(v => _viewModel.ShowAll.Value = v);
        _viewModel.IsBusy.ObserveOnUIDispatcher()
            .Subscribe(v => pfp.IsBusy = v);
        return pfp;
    }

    protected override void FlushPendingSearch() => _viewModel.FlushSearch();
}
