using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The settings of a brush in its window, below the parts that the window has for its kind and its colors.
internal sealed partial class BrushFieldsView : UserControl
{
    public BrushFieldsView()
    {
        InitializeComponent();
        // Of three icons each.
        PropertyFieldsPanel.SetSharedRow(alignmentX, new SharedRowField(null, 92));
        PropertyFieldsPanel.SetSharedRow(alignmentY, new SharedRowField(null, 92));
    }

    private BrushEditorViewModel? Owner => (DataContext as BrushFieldsViewModel)?.Owner is { IsDisposed: false } owner ? owner : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var viewModel = DataContext as BrushFieldsViewModel;
        alignmentX.Content = FieldLayout.CreateIcons(viewModel?.AlignmentX);
        alignmentY.Content = FieldLayout.CreateIcons(viewModel?.AlignmentY);
        alignment.IsVisible = alignmentX.Content is not null || alignmentY.Content is not null;
    }

    private void EditClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is { } owner
            && (DataContext as BrushFieldsViewModel)?.Drawable?.Drawable.Value is { } drawable
            && owner.GetService<IEditorContext>() is { } editorContext)
        {
            ObjectPropertyTabViewModel.Open(editorContext, drawable, owner);
        }
    }

    // Of the kind that is already chosen, or an image.
    private async void ChooseFileClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        bool isVideo = (DataContext as BrushFieldsViewModel)?.Drawable?.Drawable.Value is SourceVideo;
        FilePickerOpenOptions options = isVideo
            ? MediaSourceEditorHelper.CreateOpenOptions(
                CoreObjectPickerHelper.GetDecoders(this, owner), GraphicsStrings.SourceVideo, decoder => decoder.VideoExtensions())
            : SharedFilePickerOptions.OpenImage();
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(options);
        using IDisposable ownership = SharedFilePickerOptions.OwnStorageFiles(files);
        if (files is [var file] && file.TryGetLocalPath() is { } path) owner.ChooseDrawableFile(path, isVideo);
    }

    private async void ChangeDrawableClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner) return;

        object? result = await PickerGuard.RunAsync(this, drawableButton, () => CoreObjectPickerHelper.ShowTypeOrReferenceAsync(
            this, owner, KnownLibraryItemFormats.Drawable, typeof(Drawable), captureThumbnails: false, owner.GetAvailableDrawableTargets));
        switch (result)
        {
            case Type type:
                owner.ChangeDrawableType(type);
                break;
            case SingleTypeLibraryItem item:
                owner.ChangeDrawableType(item.ImplementationType, item.Id);
                break;
            case Drawable target:
                owner.SetDrawableTarget(target);
                break;
        }
    }

    private async void ChangeReferenceClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is { } owner) await TargetSelectionHelper.PickTargetAsync(this, referenceButton, owner);
    }
}
