using Beutl.Editor.PropertyEditors;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The services of an editor that takes the place of viewModel, or of a part of it, to edit what belongs elsewhere: those of
// viewModel, with the element that holds the object it edits. A row sits in the host's wrapper, so this editor gets none.
internal sealed class LinkedEditorServices(PropertyEditorViewModel viewModel, CoreObject owner)
    : IServiceProvider, IPropertyEditorContextVisitor
{
    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Element))
            return (owner as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true);
        if (serviceType == typeof(GraphNode))
            return (owner as IHierarchical)?.FindHierarchicalParent<GraphNode>(includeSelf: true);
        if (serviceType == typeof(IPropertyEditorMirror) || serviceType == typeof(IPropertyEditorControlHost))
            return null;

        return viewModel.GetService(serviceType);
    }

    public void Visit(IPropertyEditorContext context)
    {
    }
}
