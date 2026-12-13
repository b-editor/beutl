namespace Beutl.Editor.Operations;

public interface ICollectionChangeOperation
{
    CoreObject Object { get; }

    string PropertyPath { get; }

    IEnumerable<object?> Items { get; }
}

// The shape of a collection edit, for readers that summarize history without knowing T.
internal enum CollectionChangeKind
{
    Added,
    Removed,
    Moved
}

internal interface ICollectionChangeKindSource
{
    CollectionChangeKind Kind { get; }

    int? OldIndex => null;

    int? NewIndex => null;

    int? Count => null;
}
