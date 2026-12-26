using Beutl.Engine;

namespace Beutl.Editor.Operations;

public sealed class RemoveCollectionRangeOperation<T>
    : CollectionChangeOperation<T>,
        ICollectionChangeOperation,
        ICollectionChangeKindSource,
        ICollectionRemoval
{
    public required int Index { get; set; }

    public required T[] Items { get; set; }

    IEnumerable<object?> ICollectionChangeOperation.Items => Items.Cast<object?>();

    CollectionChangeKind ICollectionChangeKindSource.Kind => CollectionChangeKind.Removed;

    bool ICollectionRemoval.Reverses(ChangeOperation operation) =>
        operation is InsertCollectionRangeOperation<T> insertion
        && IsOfSameList(insertion)
        && insertion.Index == Index
        && insertion.Items.Length == Items.Length
        && insertion.Items.Zip(Items).All(pair => IsSame(pair.First, pair.Second));

    protected override void ApplyToEngineProperty(IListProperty<T> listProperty)
    {
        RemoveItems(listProperty, Index, Items, listProperty.RemoveRange);
    }

    protected override void ApplyTo(IList<T> list)
    {
        RemoveItems(list, Index, Items);
    }

    protected override void RevertTo(IList<T> list)
    {
        int index = GetInsertionIndex(list, Index);
        for (int i = 0; i < Items.Length; i++)
        {
            list.Insert(index + i, Items[i]);
        }
    }
}
