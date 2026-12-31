using Beutl.Audio;
using Reactive.Bindings;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

[Flags]
internal enum ElementEdges
{
    None = 0,
    Start = 1,
    End = 2
}

// The edges of an element that the chosen edit point moves, and those that a click at the pointer would choose.
// Stopped says that the last move could not go on.
internal readonly record struct ElementEdgeMark(ElementEdges Chosen, ElementEdges Hovered, bool IsStopped)
{
    public bool IsEmpty => Chosen == ElementEdges.None && Hovered == ElementEdges.None;
}

public sealed partial class ElementViewModel
{
    internal ReactivePropertySlim<ElementEdgeMark> EdgeMark { get; } = new();

    internal bool HasOnlySounds() => Model.Objects.Count > 0 && Model.Objects.All(item => item is Sound);
}
