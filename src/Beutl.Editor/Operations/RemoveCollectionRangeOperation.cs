using Beutl.Engine;

namespace Beutl.Editor.Operations;

public sealed class RemoveCollectionRangeOperation<T> : CollectionChangeOperation<T>, ICollectionChangeOperation,
    ICollectionChangeKindSource
{
    public required int Index { get; set; }

    public required T[] Items { get; set; }

    IEnumerable<object?> ICollectionChangeOperation.Items => Items.Cast<object?>();

    CollectionChangeKind ICollectionChangeKindSource.Kind => CollectionChangeKind.Removed;

    int? ICollectionChangeKindSource.Index => Index;

    int? ICollectionChangeKindSource.Count => Items.Length;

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
