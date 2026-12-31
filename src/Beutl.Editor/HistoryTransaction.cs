using Beutl.Editor.Operations;

namespace Beutl.Editor;

public sealed class HistoryTransaction
{
    private readonly List<ChangeOperation> _operations = new();
    private readonly Dictionary<MergeKey, int> _mergeCandidates = [];
    // The last change recorded of each list, which a removal can reverse.
    private readonly Dictionary<MergeKey, ChangeOperation> _listChanges = [];
    private bool _hasCustomMerges;
    // Recording observes operations already applied to the model. Track successful
    // execution per operation so retrying a partial undo/redo does not repeat it.
    private readonly List<bool> _applied = new();

    internal HistoryTransaction(long id)
    {
        Id = id;
    }

    public long Id { get; }

    // Monotonic commit order on the owning HistoryManager; unlike Id (creation order),
    // this strictly increases as transactions commit even when an earlier empty slot is reused.
    internal long CommitSequence { get; set; }

    public HistoryOrigin Origin { get; internal set; } = HistoryOrigin.User;

    public DateTimeOffset Timestamp { get; internal set; }

    internal bool HasUncertainFailure { get; private set; }

    private void ExecuteOperation(int index, bool apply)
    {
        try
        {
            if (apply) _operations[index].Apply(); else _operations[index].Revert();
            _applied[index] = apply;
        }
        catch
        {
            if (_operations[index].FailureState == ChangeOperationFailureState.Completed)
                _applied[index] = apply;
            else if (_operations[index].FailureState != ChangeOperationFailureState.Unchanged)
                HasUncertainFailure = true;
            throw;
        }
    }

    public string? Name { get; set; }

    public string? DisplayName { get; set; }

    public IReadOnlyList<ChangeOperation> Operations => _operations;

    public bool HasOperations => _operations.Count > 0;

    public int OperationCount => _operations.Count;

    internal void AddOperation(ChangeOperation operation)
    {
        if (CancelsInsertion(operation)) return;

        _operations.Add(operation);
        _applied.Add(true);
        if (!_hasCustomMerges && TryGetMergeKey(operation, out MergeKey key))
        {
            if (!_mergeCandidates.TryGetValue(key, out int index))
            {
                _mergeCandidates[key] = _operations.Count - 1;
                return;
            }
            if (_applied[index] && _operations[index] is IMergableChangeOperation candidate
                && candidate.TryMerge(operation))
            {
                _operations.RemoveAt(_operations.Count - 1);
                _applied.RemoveAt(_applied.Count - 1);
                if (candidate.IsNoop)
                {
                    _operations.RemoveAt(index);
                    _applied.RemoveAt(index);
                    RebuildMergeCandidates();
                }
                return;
            }
        }
        else if (operation is IMergableChangeOperation)
        {
            // Extension operations may merge across identities. Preserve their existing policy.
            _hasCustomMerges = true;
            _mergeCandidates.Clear();
        }
        else if (!_hasCustomMerges)
        {
            return;
        }

        CompactOperations();
        if (!_hasCustomMerges) RebuildMergeCandidates();
    }

    // Taking out what the change of a list before put in leaves nothing of the two, as when an edit takes back a keyframe
    // it added, so the insertion goes and the removal is not kept. Both stay when what was recorded between them edits the
    // items, or does not say what it edits. An edit of what is inside an item goes with it, or an undo would change something
    // that is no longer there.
    private bool CancelsInsertion(ChangeOperation operation)
    {
        if (operation is not ICollectionChangeOperation change) return false;

        var list = new MergeKey(change.Object, change.PropertyPath, typeof(ICollectionChangeOperation));
        ChangeOperation? last = _listChanges.GetValueOrDefault(list);
        _listChanges[list] = operation;
        if (last is null || operation is not ICollectionRemoval removal || !removal.Reverses(last)) return false;

        int index = _operations.LastIndexOf(last);
        if (index < 0 || !_applied[index]) return false;
        List<int>? inside = null;
        for (int i = index + 1; i < _operations.Count; i++)
        {
            object? target = ChangeOperationTargets.Find(_operations[i]).Target;
            if (target is null || change.Items.Any(item => ReferenceEquals(item, target))) return false;
            if (IsInside(target, change.Items)) (inside ??= []).Add(i);
        }

        if (inside is not null && !CameFromElsewhere(change.Items, index, inside))
        {
            for (int i = inside.Count - 1; i >= 0; i--)
            {
                _operations.RemoveAt(inside[i]);
                _applied.RemoveAt(inside[i]);
            }
        }

        _operations.RemoveAt(index);
        _applied.RemoveAt(index);
        _listChanges.Remove(list);
        if (!_hasCustomMerges) RebuildMergeCandidates();
        return true;
    }

    private static bool IsInside(object target, IEnumerable<object?> items)
    {
        for (IHierarchical? holder = (target as IHierarchical)?.HierarchicalParent; holder is not null; holder = holder.HierarchicalParent)
        {
            if (items.Any(item => ReferenceEquals(item, holder))) return true;
        }

        return false;
    }

    // Whether one of the items, or what is in them, can have been taken out of another place, where an undo puts it back with what
    // it held then. The operation at insertion put the items in, and those in inside edit what is in them.
    private bool CameFromElsewhere(IEnumerable<object?> items, int insertion, List<int> inside)
    {
        for (int i = 0; i < _operations.Count; i++)
        {
            if (i == insertion || inside.Contains(i)) continue;
            if (ChangeOperationTargets.RetainedValues(_operations[i]) is not { } values
                || values.Any(value => value is not null
                                       && (items.Any(item => ReferenceEquals(item, value)) || IsInside(value, items))))
            {
                return true;
            }
        }

        return false;
    }

    // The built-in setters merge only writes of the same type to the same object and property.
    // Indexing their merge candidates avoids scanning prior operations for every step of a bulk edit.
    private static bool TryGetMergeKey(ChangeOperation operation, out MergeKey key)
    {
        Type type = operation.GetType();
        switch (operation)
        {
            case IUpdatePropertyValueOperation value when type.IsGenericType
                && type.GetGenericTypeDefinition() == typeof(UpdatePropertyValueOperation<>):
                key = new MergeKey(value.Object, value.PropertyPath, type);
                return true;
            case UpdateSplineEasingOperation spline:
                key = new MergeKey(spline.Easing, spline.PropertyPath, type);
                return true;
            case UpdateSpringEasingOperation spring:
                key = new MergeKey(spring.Easing, spring.PropertyPath, type);
                return true;
            case UpdateNodeMemberOperation node:
                key = new MergeKey(node.NodeMember, node.PropertyPath, type);
                return true;
            default:
                key = default;
                return false;
        }
    }

    private void RebuildMergeCandidates()
    {
        _mergeCandidates.Clear();
        for (int i = 0; i < _operations.Count; i++)
            if (TryGetMergeKey(_operations[i], out MergeKey key)) _mergeCandidates[key] = i;
    }

    private readonly record struct MergeKey(object Owner, string PropertyPath, Type OperationType)
    {
        public bool Equals(MergeKey other) => ReferenceEquals(Owner, other.Owner)
            && PropertyPath == other.PropertyPath && OperationType == other.OperationType;

        public override int GetHashCode()
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Owner), PropertyPath, OperationType);
    }

    private void CompactOperations()
    {
        // Earlier pairs were compacted when recorded. Only the new operation (and an
        // operation changed by merging it) can need another comparison.
        int i = _operations.Count - 1;
        while (i > 0)
        {
            int mergedIndex = -1;
            for (int j = i - 1; j >= 0; j--)
            {
                if (_applied[i] == _applied[j]
                    && _operations[j] is IMergableChangeOperation mergableChangeOperation
                    && mergableChangeOperation.TryMerge(_operations[i]))
                {
                    _operations.RemoveAt(i);
                    _applied.RemoveAt(i);
                    // Writes that returned to the starting value leave nothing to undo. Keeping
                    // them would turn the next commit, from any feature, into an empty entry.
                    if (mergableChangeOperation.IsNoop)
                    {
                        _operations.RemoveAt(j);
                        _applied.RemoveAt(j);
                        return;
                    }
                    mergedIndex = j;
                    break;
                }
            }
            i = mergedIndex;
        }
    }

    internal void Apply()
    {
        ThrowIfUncertainFailure();
        for (int i = 0; i < _operations.Count; i++)
        {
            if (_applied[i]) continue;
            ExecuteOperation(i, apply: true);
        }
    }

    internal void Revert()
    {
        ThrowIfUncertainFailure();
        for (int i = _operations.Count - 1; i >= 0; i--)
        {
            if (!_applied[i]) continue;
            ExecuteOperation(i, apply: false);
        }
    }

    private void ThrowIfUncertainFailure()
    {
        if (HasUncertainFailure) throw new InvalidOperationException("This transaction has uncertain partial execution and cannot be replayed.");
    }
}
