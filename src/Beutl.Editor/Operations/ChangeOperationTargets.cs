namespace Beutl.Editor.Operations;

// What an operation changes, as the saves that write only what changed place it: the object it edits, and the items a
// collection edit adds, removes or moves. The target is null for an operation that names none, and for an easing curve
// without a parent.
internal static class ChangeOperationTargets
{
    public static (object? Target, IEnumerable<object?> Items) Find(ChangeOperation operation)
    {
        switch (operation)
        {
            case IUpdatePropertyValueOperation update:
                return (update.Object, []);
            case ICollectionChangeOperation collection:
                return (collection.Object, collection.Items);
            case UpdateNodeMemberOperation member:
                return (member.NodeMember, []);
            case UpdateSplineEasingOperation easing:
                return (easing.Parent, []);
            case UpdateSpringEasingOperation easing:
                return (easing.Parent, []);
            default:
                return (null, []);
        }
    }

    // The values an operation keeps for Undo and Redo, or null when it cannot say.
    public static IEnumerable<object?>? RetainedValues(ChangeOperation operation)
    {
        switch (operation)
        {
            case IUpdatePropertyValueOperation update:
                return [update.OldValue, update.NewValue];
            case ICollectionChangeOperation collection:
                return collection.Items;
            case UpdateNodeMemberOperation member:
                return [member.OldValue, member.NewValue];
            case UpdateSplineEasingOperation:
            case UpdateSpringEasingOperation:
            case CustomOperation { RetainsNoValues: true }:
                return [];
            default:
                return null;
        }
    }
}
