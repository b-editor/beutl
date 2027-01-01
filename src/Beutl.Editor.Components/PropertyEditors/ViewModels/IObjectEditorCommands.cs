using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The copy, paste and template commands of an object value's editor; its menus call them through ObjectEditorCommands.
internal interface IObjectEditorCommands
{
    bool IsDisposed { get; }

    IPropertyAdapter PropertyAdapter { get; }

    IReadOnlyReactiveProperty<bool> CanCopy { get; }

    // Set when a menu opens, by RefreshCanPasteAsync.
    ReactivePropertySlim<bool> CanPaste { get; }

    IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => ObjectEditorCommands.Never;

    DataFormat<string>? PasteFormat { get; }

    Type? TemplateBaseType => null;

    bool IsTemplateGroup => false;

    ICoreSerializable? GetCopyTarget();

    ICoreSerializable? GetTemplateTarget() => null;

    bool TryPasteJson(string json);

    bool ApplyTemplate(ObjectTemplateItem template) => false;

    // For what a new object needs around it. Called before the step of the history that adds it ends.
    void OnObjectAdded(object added)
    {
    }
}

internal static class ObjectEditorCommands
{
    public static readonly IReadOnlyReactiveProperty<bool> Never = new ReactivePropertySlim<bool>(false);

    public static async ValueTask<bool> CopyAsync(this IObjectEditorCommands editor)
    {
        if (editor.PasteFormat is null) return false;
        if (editor.GetCopyTarget() is not { } obj) return false;
        if (ResolveClipboard(editor) is not (var clipboard, var format)) return false;
        return await CoreObjectClipboard.CopyAsync(clipboard, obj, format);
    }

    public static async ValueTask<bool> PasteAsync(this IObjectEditorCommands editor)
    {
        // TryPasteJson checks the edit it makes; a paste over content that could not be loaded repairs it.
        var viewModel = (PropertyEditorViewModel)editor;
        if (!viewModel.CanReplaceContent) return false;
        if (ResolveClipboard(editor) is not (var clipboard, var format)) return false;
        string? json = await CoreObjectClipboard.TryGetJsonAsync(clipboard, format);
        return json != null && editor.TryPasteJson(json);
    }

    public static async ValueTask RefreshCanPasteAsync(this IObjectEditorCommands editor)
    {
        if (ResolveClipboard(editor) is not (var clipboard, var format))
        {
            editor.CanPaste.Value = false;
            return;
        }
        try
        {
            string? json = await CoreObjectClipboard.TryGetJsonAsync(clipboard, format);
            editor.CanPaste.Value = json != null;
        }
        catch
        {
            editor.CanPaste.Value = false;
        }
    }

    public static bool IsListItemAdapter(this IObjectEditorCommands editor) => editor.PropertyAdapter is IListItemAccessor;

    // The editor's clipboard and the name of the format it copies and pastes, or null without a format or clipboard.
    private static (IClipboardGateway Clipboard, string Format)? ResolveClipboard(IObjectEditorCommands editor)
    {
        if (editor.PasteFormat is not { } format) return null;
        if (AvaloniaClipboardGateway.Resolve((PropertyEditorViewModel)editor, stringFormat: format) is not { } clipboard) return null;
        return (clipboard, AvaloniaClipboardGateway.GetStringFormatName(format));
    }

    public static bool AddTemplateAsListItem(this IObjectEditorCommands editor, ObjectTemplateItem template)
    {
        var viewModel = (PropertyEditorViewModel)editor;
        if (!viewModel.IsElementEditable) return false;
        if (editor.PropertyAdapter is not IListItemAccessor accessor) return false;
        if (template.CreateInstance() is not { } instance) return false;

        try
        {
            int insertIndex = Math.Clamp(accessor.Index, 0, accessor.List.Count);
            accessor.List.Insert(insertIndex, instance);
            editor.OnObjectAdded(instance);
            viewModel.Commit(CommandNames.ApplyTemplate);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IEnumerable<ObjectTemplateItem> GetApplicableTemplates(this IObjectEditorCommands editor, ObjectTemplateService templates)
        => editor.TemplateBaseType is { } t ? templates.FindByBaseType(t) : [];

    public static string GetTemplateDefaultName(this IObjectEditorCommands editor)
    {
        if (editor.GetTemplateTarget() is { } target)
            return TypeDisplayHelpers.GetLocalizedName(target.GetType());
        return string.Empty;
    }
}
