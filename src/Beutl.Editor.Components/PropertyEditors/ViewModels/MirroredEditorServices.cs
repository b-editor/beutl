using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The services of editor, with a mirror that edits in other elements what mirror finds there.
internal sealed class MirroredEditorServices(IServiceProvider editor, IPropertyEditorMirror mirror) : IServiceProvider, IPropertyEditorContextVisitor
{
    public object? GetService(Type serviceType)
        => serviceType == typeof(IPropertyEditorMirror) ? mirror : editor.GetService(serviceType);

    public void Visit(IPropertyEditorContext context)
    {
    }
}
