using System.Collections;
using System.Text.RegularExpressions;
using Beutl.Animation;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// The objects a scene's expressions name, kept by element so an edit re-reads only the elements it touched rather
// than the whole scene. It learns of edits from the scene's change operations, so it must see every one of them.
// Use it on the thread that edits the scene.
internal sealed partial class PropertyReferenceIndex(Scene scene)
{
    [GeneratedRegex(
        """(?<![0-9a-f])\{?(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})\}?(?![0-9a-f])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    private readonly Dictionary<Element, ExpressionRead[]> _elements = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Guid, List<Reader>> _readers = [];
    private readonly EditedElements _stale = new(scene);
    private readonly Dictionary<CoreObject, HashSet<Guid>> _reads = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _visited = new(ReferenceEqualityComparer.Instance);

    // Element walks so far, for tests.
    internal int ScannedElements { get; private set; }

    public void Invalidate(ChangeOperation operation) => _stale.Add(operation);

    public IReadOnlySet<Element> GetAffectedElements(ICollection<ChangeOperation> operations)
    {
        Refresh();
        var affected = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        if (_readers.Count == 0 || operations.Count == 0)
            return affected;

        var changed = new HashSet<Guid>();
        var pending = new Queue<Guid>();
        bool unknown = false;

        void AddChanged(Guid id)
        {
            if (changed.Add(id))
                pending.Enqueue(id);
        }

        void AddChain(object? target)
        {
            if (target is ICoreObject coreObject)
                AddChanged(coreObject.Id.Value);

            if (target is not IHierarchical hierarchical || ReferenceEquals(hierarchical, scene))
                return;

            for (IHierarchical? current = hierarchical.HierarchicalParent;
                 current != null && !ReferenceEquals(current, scene);
                 current = current.HierarchicalParent)
            {
                if (current is ICoreObject parent)
                    AddChanged(parent.Id.Value);
            }
        }

        foreach (ChangeOperation operation in operations)
        {
            (object? target, IEnumerable<object?> items) = ChangeOperationTargets.Find(operation);
            if (target is null)
            {
                unknown = true;
            }
            else
            {
                AddChain(target);
            }

            if (operation is not ICollectionChangeOperation)
                continue;

            foreach (object? item in items)
            {
                if (item is null)
                    continue;

                if (item is ICoreObject itemObject)
                    AddChanged(itemObject.Id.Value);

                foreach (object obj in ChildObjects.Walk(item, static child => child is ProjectItem or Element))
                {
                    if (obj is ICoreObject contained)
                        AddChanged(contained.Id.Value);
                }
            }
        }

        if (unknown)
            return new HashSet<Element>(scene.Children, ReferenceEqualityComparer.Instance);

        while (pending.TryDequeue(out Guid id))
        {
            if (!_readers.TryGetValue(id, out List<Reader>? readers))
                continue;

            foreach (Reader reader in readers)
            {
                affected.Add(reader.Element);
                AddChain(reader.Holder);
            }
        }

        return affected;
    }

    private void Refresh()
    {
        if (_stale.All)
        {
            foreach (Element element in scene.Children)
                Rescan(element);
        }
        else
        {
            foreach (Element element in _stale.Elements)
            {
                if (ReferenceEquals(element.HierarchicalParent, scene))
                    Rescan(element);
            }

            if (_elements.Count < scene.Children.Count)
            {
                foreach (Element element in scene.Children)
                {
                    if (!_elements.ContainsKey(element))
                        Rescan(element);
                }
            }
        }

        _stale.Clear();

        if (_elements.Count > scene.Children.Count)
        {
            var children = new HashSet<Element>(scene.Children, ReferenceEqualityComparer.Instance);
            foreach (Element element in _elements.Keys.Where(element => !children.Contains(element)).ToArray())
            {
                RemoveReaders(element, _elements[element]);
                _elements.Remove(element);
            }
        }
    }

    private void Rescan(Element element)
    {
        ScannedElements++;
        _visited.Clear();
        _reads.Clear();
        Walk(element, element, _reads, _visited);

        var entries = new ExpressionRead[_reads.Count];
        int index = 0;
        foreach ((CoreObject holder, HashSet<Guid> ids) in _reads)
        {
            entries[index++] = new ExpressionRead(holder, [.. ids]);
        }

        if (_elements.TryGetValue(element, out ExpressionRead[]? previous))
            RemoveReaders(element, previous);

        _elements[element] = entries;
        foreach (ExpressionRead read in entries)
        {
            foreach (Guid id in read.Ids)
            {
                if (!_readers.TryGetValue(id, out List<Reader>? list))
                    _readers[id] = list = [];
                list.Add(new Reader(element, read.Holder));
            }
        }
    }

    private void RemoveReaders(Element element, IReadOnlyList<ExpressionRead> reads)
    {
        foreach (ExpressionRead read in reads)
        {
            foreach (Guid id in read.Ids)
            {
                if (!_readers.TryGetValue(id, out List<Reader>? list))
                    continue;

                list.RemoveAll(reader => ReferenceEquals(reader.Element, element));
                if (list.Count == 0)
                    _readers.Remove(id);
            }
        }
    }

    private void Walk(object? value, Element root, Dictionary<CoreObject, HashSet<Guid>> reads, HashSet<object> visited)
    {
        if (value is null or string)
            return;

        if (value is IOptional optional)
        {
            if (optional.HasValue)
                Walk(optional.ToObject().GetValueOrDefault(), root, reads, visited);
            return;
        }

        if (value.GetType().IsValueType || !visited.Add(value))
            return;

        switch (value)
        {
            case IProperty property:
                WalkProperty(property, root, reads, visited);
                break;
            case CoreObject core:
                WalkCoreObject(core, root, reads, visited);
                break;
            case INodeMember member:
                WalkNodeMember(member, root, reads, visited);
                break;
            case IExpressionPropertyAdapter adapter:
                ScanExpression(adapter.Expression, adapter.GetEngineProperty()?.GetOwnerObject() as CoreObject ?? root, reads);
                if (adapter is IChildObjectSource adapterSource)
                {
                    foreach (object? child in adapterSource.GetChildObjects())
                        Walk(child, root, reads, visited);
                }
                else
                {
                    Walk(adapter.GetValue(), root, reads, visited);
                    if (adapter is IAnimatablePropertyAdapter animatable)
                        Walk(animatable.Animation, root, reads, visited);
                }

                break;
            case IChildObjectSource source:
                foreach (object? child in source.GetChildObjects())
                    Walk(child, root, reads, visited);
                break;
            case IDictionary dictionary:
                foreach (object? item in dictionary.Values)
                    Walk(item, root, reads, visited);
                break;
            case IEnumerable items:
                foreach (object? item in items)
                    Walk(item, root, reads, visited);
                break;
        }
    }

    private void WalkCoreObject(CoreObject core, Element root, Dictionary<CoreObject, HashSet<Guid>> reads, HashSet<object> visited)
    {
        if (!ReferenceEquals(core, root) && core is ProjectItem or Element)
            return;

        foreach (IProperty property in core.Properties)
            WalkProperty(property, root, reads, visited);

        if (core is INodeMember member)
            WalkNodeMember(member, root, reads, visited);
    }

    private void WalkProperty(IProperty property, Element root, Dictionary<CoreObject, HashSet<Guid>> reads, HashSet<object> visited)
    {
        if (property is IExpressionProperty expressionProperty)
        {
            if (expressionProperty.Expression is { } expression)
            {
                ScanExpression(expression, expressionProperty.GetOwnerObject() as CoreObject ?? root, reads);
                if (expressionProperty.GetPropertyAnimation() is { } animation)
                    Walk(animation, root, reads, visited);
            }

            if (!expressionProperty.IsReference)
                WalkValue(property.Value, root, reads, visited);
        }
        else
        {
            WalkValue(property.Value, root, reads, visited);
        }
    }

    private void WalkValue(object? value, Element root, Dictionary<CoreObject, HashSet<Guid>> reads, HashSet<object> visited)
    {
        if (value is null or string)
            return;
        if (value is IOptional optional)
        {
            if (optional.HasValue)
                WalkValue(optional.ToObject().GetValueOrDefault(), root, reads, visited);
            return;
        }

        if (!value.GetType().IsValueType)
            Walk(value, root, reads, visited);
    }

    private void WalkNodeMember(INodeMember member, Element root, Dictionary<CoreObject, HashSet<Guid>> reads, HashSet<object> visited)
    {
        if (member.Property is not { } adapter)
            return;

        if (adapter is IExpressionPropertyAdapter expressionAdapter)
        {
            ScanExpression(expressionAdapter.Expression,
                expressionAdapter.GetEngineProperty()?.GetOwnerObject() as CoreObject ?? member as CoreObject ?? root, reads);
        }

        if (adapter is IChildObjectSource source)
        {
            foreach (object? child in source.GetChildObjects())
                Walk(child, root, reads, visited);
        }
        else
        {
            Walk(adapter.GetValue(), root, reads, visited);
            if (adapter is IAnimatablePropertyAdapter animatable)
                Walk(animatable.Animation, root, reads, visited);
        }
    }

    private static void ScanExpression(IExpression? expression, CoreObject holder,
        Dictionary<CoreObject, HashSet<Guid>> reads)
    {
        if (expression is null)
            return;

        var seen = new HashSet<IExpression>(ReferenceEqualityComparer.Instance);
        for (IExpression? current = expression; current != null && seen.Add(current); current = current.Replaced)
        {
            if (current is IReferenceExpression reference)
            {
                AddId(reference.ObjectId);
            }
            else
            {
                foreach (Match match in GuidPattern().Matches(current.ExpressionString))
                {
                    if (Guid.TryParse(match.Value.Trim('{', '}'), out Guid id))
                        AddId(id);
                }
            }

            void AddId(Guid id)
            {
                if (!reads.TryGetValue(holder, out HashSet<Guid>? ids))
                    reads[holder] = ids = [];
                ids.Add(id);
            }
        }
    }

    private readonly record struct ExpressionRead(CoreObject Holder, Guid[] Ids);

    private readonly record struct Reader(Element Element, CoreObject Holder);
}
