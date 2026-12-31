using Beutl.NodeGraph;

using Reactive.Bindings;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

public class NodeMemberViewModel : IDisposable
{
    private bool _disposedValue;

    public NodeMemberViewModel(INodeMember? nodeMember, IPropertyEditorContext? propertyEditorContext, GraphNodeViewModel nodeViewModel)
    {
        if (nodeMember is NodeMember nodeMemberObj)
        {
            string GetLabel() => nodeMemberObj.Display.Value?.GetName() ?? nodeMemberObj.Name.Value ?? string.Empty;
            Name = nodeMemberObj.Display.GetObservable().Skip(1).Select(static _ => 0)
                .Merge(nodeMemberObj.Name.GetObservable().Skip(1).Select(static _ => 0))
                .Select(_ => GetLabel())
                .ToReadOnlyReactiveProperty(GetLabel())!;
        }
        else
        {
            Name = Observable.ReturnThenNever(nodeMember?.Name.Value ?? string.Empty).ToReadOnlyReactiveProperty()!;
        }

        Model = nodeMember;
        PropertyEditorContext = propertyEditorContext;
        GraphNode = nodeViewModel.GraphNode;
        GraphNodeViewModel = nodeViewModel;
    }

    public ReadOnlyReactiveProperty<string> Name { get; }

    public INodeMember? Model { get; }

    public IPropertyEditorContext? PropertyEditorContext { get; }

    public GraphNode GraphNode { get; }

    public GraphNodeViewModel GraphNodeViewModel { get; }

    public void Dispose()
    {
        if (!_disposedValue)
        {
            OnDispose();
            _disposedValue = true;
        }
    }

    protected virtual void OnDispose()
    {
        PropertyEditorContext?.Dispose();
        Name.Dispose();
    }
}
