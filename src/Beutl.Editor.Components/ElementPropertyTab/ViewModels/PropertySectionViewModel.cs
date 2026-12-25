using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// A part of the element panel with a title of its own; the first one has none, as the panel's head names it.
internal abstract class PropertySectionViewModel(string? title) : IDisposable
{
    public string? Title { get; } = title;

    // The field or row that shows target's propertyName, or target itself; opens the rows on the way to it.
    public abstract IPropertyEditorContext? Find(CoreObject target, string? propertyName);

    public virtual void Dispose()
    {
    }
}

// Fields one after the other.
internal sealed class FieldsSectionViewModel(string? title, IReadOnlyList<IPropertyEditorContext> fields)
    : PropertySectionViewModel(title)
{
    public IReadOnlyList<IPropertyEditorContext> Fields { get; } = fields;

    public override IPropertyEditorContext? Find(CoreObject target, string? propertyName)
        => EngineObjectPropertyViewModel.FindEditor(Fields, target, propertyName);
}

// The objects a property holds, such as effects, one row each.
internal sealed class ObjectListSectionViewModel : PropertySectionViewModel
{
    public ObjectListSectionViewModel(string? title, IObjectListEditorViewModel editor) : base(title)
    {
        Editor = editor;
        editor.MakeRows();
    }

    public IObjectListEditorViewModel Editor { get; }

    public override IPropertyEditorContext? Find(CoreObject target, string? propertyName)
        => Editor.FindRow(target, propertyName);
}
