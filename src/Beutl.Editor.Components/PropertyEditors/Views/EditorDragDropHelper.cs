using System.Diagnostics.CodeAnalysis;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal static class EditorDragDropHelper
{
    public static bool TryHandleEditorDrop<TItem>(
        ObjectTemplateService templates,
        DragEventArgs e,
        DataFormat<string> dataFormat,
        Func<string, bool> tryPasteJson,
        Action<TItem> onTemplateInstance,
        Func<Type, string?, bool> onTypePayload
    )
        where TItem : class
    {
        if (
            TryLoadDroppedTemplate(templates, e, out ObjectTemplateItem? template)
            && template.CreateInstance() is TItem instance
        )
        {
            onTemplateInstance(instance);
            return true;
        }

        if (e.DataTransfer.TryGetValue(dataFormat) is not { } data)
        {
            return false;
        }

        if (CoreObjectClipboard.IsJsonData(data))
        {
            return tryPasteJson(data);
        }

        if (TypeFormat.ToType(data) is { } type)
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            return onTypePayload(type, libraryItemId);
        }

        return false;
    }

    // Adds what is dropped on the editor of a list of objects to the list.
    public static void HandleEditorDrop(DragEventArgs e, IObjectListEditorViewModel viewModel)
    {
        if (
            viewModel.PasteFormat is { } format
            && TryHandleEditorDrop<object>(
                ((IServiceProvider)viewModel).GetRequiredService<ObjectTemplateService>(),
                e,
                format,
                tryPasteJson: viewModel.TryPasteJson,
                onTemplateInstance: instance => viewModel.TryAddItem(instance),
                onTypePayload: (type, libraryItemId) =>
                {
                    viewModel.AddItem(type, libraryItemId);
                    return true;
                }
            )
        )
        {
            e.Handled = true;
        }
    }

    public static bool TryLoadDroppedTemplate(
        ObjectTemplateService templates,
        DragEventArgs e,
        [NotNullWhen(true)] out ObjectTemplateItem? template
    )
    {
        if (
            e.DataTransfer.TryGetFile()?.TryGetLocalPath() is { } droppedFile
            && string.Equals(Path.GetExtension(droppedFile), ".json", StringComparison.OrdinalIgnoreCase)
            && templates.TryLoadFromFile(droppedFile) is { } loaded
        )
        {
            template = loaded;
            return true;
        }

        template = null;
        return false;
    }

    public static bool TryApplyDroppedTemplate(DragEventArgs e, IObjectEditorCommands viewModel)
    {
        var templates = ((IServiceProvider)viewModel).GetRequiredService<ObjectTemplateService>();
        return TryLoadDroppedTemplate(templates, e, out ObjectTemplateItem? template)
            && viewModel.ApplyTemplate(template);
    }

    public static void HandleTemplateFileDragOver(DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy | DragDropEffects.Link;
            e.Handled = true;
        }
    }

    public static void HandleEditorDragOver(DragEventArgs e, DataFormat<string> dataFormat)
    {
        if (e.DataTransfer.Contains(dataFormat) || e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy | DragDropEffects.Link;
            e.Handled = true;
        }
    }
}
