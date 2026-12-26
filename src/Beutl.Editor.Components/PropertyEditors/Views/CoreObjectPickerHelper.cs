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
        Control control,
        object? editor,
        string format,
        Type baseType,
        bool captureThumbnails = false
    ) =>
        CreateTypePicker(
            control,
            editor,
            format,
            baseType,
            captureThumbnails ? LibraryThumbnailCapture.ForObject(editor as IServiceProvider) : null
        );

    // The type picker of an editor, drawing with its render services, and its library.
    internal static SelectLibraryItemDialogViewModel CreateTypePicker(
        Control control,
        object? editor,
        string format,
        Type baseType,
        Func<CancellationToken, Task<LibraryThumbnailSubject?>>? thumbnailContent
    )
    {
        return new SelectLibraryItemDialogViewModel(
            GetRenderServices(control, editor),
            ((IServiceProvider)editor!).GetRequiredService<LibraryService>(),
            format,
            baseType,
            itemsTask: null,
            allItemsTask: null,
            thumbnailContent
        );
    }

    // The editor's render services; without them, its fonts and decoders, else the ones the control inherits.
    internal static SceneRenderServices GetRenderServices(Control control, object? editor) =>
        (editor as IServiceProvider)?.GetService<SceneRenderServices>()
        ?? new SceneRenderServices(
            (editor as IServiceProvider)?.GetService<Beutl.Media.FontManager>()
                ?? Beutl.Controls.ControlFonts.GetOrCreate(control),
            GetDecoders(control, editor)
        );

    // The editor's decoders, else the ones the control's window passes down.
    internal static DecoderRegistry? GetDecoders(Control control, object? editor) =>
        ExtensionGuard.FindService<DecoderRegistry>(editor) ?? Beutl.Controls.ControlDecoders.GetDecoders(control);

    public static async Task<object?> ShowTypeOrReferenceAsync(Control control, ICoreObjectEditorViewModel viewModel)
    {
        Type propertyType = viewModel.PropertyAdapter.PropertyType;
        return await ShowTypeOrReferenceAsync(
            control,
            viewModel,
            propertyType.FullName!,
            propertyType,
            captureThumbnails: true,
            PresenterTypeAttribute.GetPresenterType(propertyType) != null ? viewModel.GetAvailableTargets : null
        );
    }

    public static Task<object?> ShowTypeOrReferenceAsync(
        Control control,
        object? editor,
        string format,
        Type baseType,
        bool captureThumbnails,
        Func<IReadOnlyList<TargetObjectInfo>>? getTargets = null
    )
    {
        var selectVm = CreateTypePicker(control, editor, format, baseType, captureThumbnails);

        if (getTargets != null)
        {
            selectVm.InitializeReferences(getTargets());
        }

        return LibraryItemPickerHelper.ShowAsync(control, selectVm, format);
    }

    // A sealed type is created directly; otherwise the picked type is created, or the picked object referenced.
    public static async Task NewInstanceOrPickAsync(
        Control control,
        Control? button,
        ICoreObjectEditorViewModel viewModel
    )
    {
        Type propertyType = viewModel.PropertyAdapter.PropertyType;

        if (propertyType.IsSealed)
        {
            viewModel.SetNewInstance(propertyType);
            return;
        }

        object? result = await PickerGuard.RunAsync(control, button, () =>
            ShowTypeOrReferenceAsync(control, viewModel)
        );

        switch (result)
        {
            case Type selectedType:
                viewModel.SetNewInstance(selectedType);
                break;
            case SingleTypeLibraryItem { InstanceFactory: not null } item:
                viewModel.SetNewInstance(item.ImplementationType, item.Id);
                break;
            case CoreObject target:
                viewModel.SetTarget(target);
                break;
        }
    }
}
