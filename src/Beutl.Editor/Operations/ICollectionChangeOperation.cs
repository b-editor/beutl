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
    Moved,
}

internal interface ICollectionChangeKindSource
{
    CollectionChangeKind Kind { get; }

    int? OldIndex => null;

    int? NewIndex => null;

    int? Count => null;
}

// A removal of items, which can be the reverse of an insertion before it.
internal interface ICollectionRemoval
{
    // Whether this takes out exactly the items that operation put into the same list, from the place it put them.
    bool Reverses(ChangeOperation operation);
}
