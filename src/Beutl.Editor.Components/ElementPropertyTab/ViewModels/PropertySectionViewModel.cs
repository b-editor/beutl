using Beutl.Editor.Components.Helpers;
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
internal class FieldsSectionViewModel(string? title, IReadOnlyList<IPropertyEditorContext> fields)
    : PropertySectionViewModel(title)
{
    // Those that show now.
    public CoreList<IPropertyEditorContext> Fields { get; } = [.. fields];

    public virtual void Show(Func<IPropertyEditorContext, bool> shows) => Fields.Update([.. fields.Where(shows)]);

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
