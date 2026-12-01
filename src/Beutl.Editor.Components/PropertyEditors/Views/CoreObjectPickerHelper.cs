using Avalonia.Controls;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Engine;
using Beutl.Media.Decoding;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal static class CoreObjectPickerHelper
{
    internal static SelectLibraryItemDialogViewModel CreateTypePicker(
        Control control, object? editor, string format, Type baseType, bool captureThumbnails = false)
        => CreateTypePicker(control, editor, format, baseType,
            captureThumbnails ? LibraryThumbnailCapture.ForObject(editor as IServiceProvider) : null);

    // The type picker of an editor, with its fonts, else the control's, and its library.
    internal static SelectLibraryItemDialogViewModel CreateTypePicker(
        Control control, object? editor, string format, Type baseType,
        Func<CancellationToken, Task<LibraryThumbnailSubject?>>? thumbnailContent)
    {
        return new SelectLibraryItemDialogViewModel(
            (editor as IServiceProvider)?.GetService<Beutl.Media.FontManager>()
                ?? Beutl.Controls.ControlFonts.GetOrCreate(control),
            ((IServiceProvider)editor!).GetRequiredService<LibraryService>(),
            format, baseType, thumbnailContent, decoders: ExtensionGuard.FindService<DecoderRegistry>(editor) ?? Beutl.Controls.ControlDecoders.GetDecoders(control));
    }

    public static async Task<object?> ShowTypeOrReferenceAsync(
        Control control,
        ICoreObjectEditorViewModel viewModel)
    {
        Type propertyType = viewModel.PropertyAdapter.PropertyType;
        return await ShowTypeOrReferenceAsync(
            control, viewModel, propertyType.FullName!, propertyType, captureThumbnails: true,
            PresenterTypeAttribute.GetPresenterType(propertyType) != null ? viewModel.GetAvailableTargets : null);
    }

    public static Task<object?> ShowTypeOrReferenceAsync(
        Control control, object? editor, string format, Type baseType, bool captureThumbnails,
        Func<IReadOnlyList<TargetObjectInfo>>? getTargets = null)
    {
        var selectVm = CreateTypePicker(control, editor, format, baseType, captureThumbnails);

        if (getTargets != null)
        {
            selectVm.InitializeReferences(getTargets());
        }

        return LibraryItemPickerHelper.ShowAsync(control, selectVm, format);
    }

    // A sealed type is created directly; otherwise the picked type is created, or the picked object referenced.
    public static async Task NewInstanceOrPickAsync(Control control, Control? button, ICoreObjectEditorViewModel viewModel)
    {
        Type propertyType = viewModel.PropertyAdapter.PropertyType;

        if (propertyType.IsSealed)
        {
            viewModel.SetNewInstance(propertyType);
            return;
        }

        object? result = await PickerGuard.RunAsync(control, button, () => ShowTypeOrReferenceAsync(control, viewModel));

        switch (result)
        {
            case Type selectedType:
                viewModel.SetNewInstance(selectedType);
                break;
            case CoreObject target:
                viewModel.SetTarget(target);
                break;
        }
    }
}
