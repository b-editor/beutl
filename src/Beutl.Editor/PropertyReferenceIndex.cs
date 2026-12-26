using System.Text.RegularExpressions;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// Which objects the expressions of a scene read, kept by element so that a query after an edit walks only the elements
// the edit changed rather than the whole scene. It learns of edits from the scene's change operations, so it must see
// every one of them. Use it on the thread that edits the scene.
internal sealed partial class PropertyReferenceIndex(Scene scene)
{
    private readonly Dictionary<Element, ExpressionRead[]> _elements = new(ReferenceEqualityComparer.Instance);
    private readonly EditedElements _stale = new(scene);
    private ExpressionRead[] _inputs = [];
    private ILookup<Guid, ExpressionRead> _readers = Array.Empty<ExpressionRead>().ToLookup(read => read.Id);

    // Element walks so far, for tests.
    internal int ScannedElements { get; private set; }

    public void Invalidate(ChangeOperation operation) => _stale.Add(operation);

    // The elements that show something else after the operations because an expression in them reads what changed,
    // directly or through the expressions of other objects.
    public IReadOnlySet<Element> GetAffectedElements(IEnumerable<ChangeOperation> operations)
    {
        Refresh();
        var affected = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        if (_readers.Count == 0)
            return affected;

        var changed = new HashSet<Guid>();
        var pending = new Queue<Guid>();
        foreach (ChangeOperation operation in operations)
        {
            (object? target, IEnumerable<object?> items) = ChangeOperationTargets.Find(operation);
            if (target is null)
            {
                // It can have changed anything.
                foreach (ExpressionRead read in _readers.SelectMany(reads => reads))
                    AddReader(read);
                return affected;
            }

            AddWithParents(target);
            // Key frames count from the start of their element.
            if (target is Element)
                AddContents(target);
            // An object that is replaced can be the one an expression names.
            if (operation is IUpdatePropertyValueOperation update)
            {
                AddContents(update.OldValue);
                AddContents(update.NewValue);
            }
            else if (operation is UpdateNodeMemberOperation member)
            {
                AddContents(member.OldValue);
                AddContents(member.NewValue);
            }

            foreach (object? item in items)
                AddContents(item);
        }

        while (pending.TryDequeue(out Guid id))
        {
            foreach (ExpressionRead read in _readers[id])
            {
                AddReader(read);
                AddWithParents(read.Holder);
            }
        }

        return affected;

        void AddReader(ExpressionRead read)
        {
            if (read.Element is { } element)
                affected.Add(element);
        }

        void Add(object? obj)
        {
            if (obj is ICoreObject { Id.Value: var id } && changed.Add(id))
                pending.Enqueue(id);
        }

        // An expression can name an object for what it holds, such as a brush for its gradient stops.
        void AddWithParents(object? obj)
        {
            for (
                object? current = obj;
                current != null && !ReferenceEquals(current, scene);
                current = (current as IHierarchical)?.HierarchicalParent
            )
            {
                Add(current);
            }
        }

        void AddContents(object? root)
        {
            if (ChildObjects.Unwrap(root) is not { } value)
                return;
            foreach (object obj in ChildObjects.Walk(value, static obj => obj is ProjectItem))
                Add(obj);
        }
    }

    private void Refresh()
    {
        bool changed = false;
        foreach (Element element in scene.Children)
        {
            if (_elements.TryGetValue(element, out ExpressionRead[]? old) && !_stale.Contains(element))
                continue;

            ScannedElements++;
            ExpressionRead[] reads = [.. Scan(element, element)];
            _elements[element] = reads;
            changed |= reads.Length > 0 || old is { Length: > 0 };
        }

        _stale.Clear();

        // Every element of the scene has an entry now, so any extra one is an element that left it.
        if (_elements.Count > scene.Children.Count)
        {
            var children = new HashSet<Element>(scene.Children, ReferenceEqualityComparer.Instance);
            foreach (Element element in _elements.Keys.Where(element => !children.Contains(element)).ToArray())
                _elements.Remove(element);
            changed = true;
        }

        // A scene has few inputs, and each holds little.
        ExpressionRead[] inputs = [.. scene.Inputs.SelectMany(input => Scan(input, null))];
        if (!inputs.SequenceEqual(_inputs))
        {
            _inputs = inputs;
            changed = true;
        }

        if (changed)
            _readers = _elements.Values.SelectMany(reads => reads).Concat(_inputs).ToLookup(read => read.Id);
    }

    private static HashSet<ExpressionRead> Scan(CoreObject root, Element? element)
    {
        var reads = new HashSet<ExpressionRead>();
        foreach (object obj in ChildObjects.Walk(root, static obj => obj is ProjectItem))
        {
            if (obj is not IExpressionProperty property)
                continue;

            for (IExpression? expression = property.Expression; expression != null; expression = expression.Replaced)
            {
                foreach (Guid id in GetNamedObjects(expression))
                    reads.Add(new ExpressionRead(element, property.GetOwnerObject() ?? root, id));
            }
        }

        return reads;
    }

    private static IEnumerable<Guid> GetNamedObjects(IExpression expression)
    {
        if (expression is IReferenceExpression reference)
            return [reference.ObjectId];

        // The whole text of a component expression is only made when something shows it.
        string text = expression is IComponentExpression component ? component.Source : expression.ExpressionString;
        return IdPattern().Matches(text).Select(match => Guid.Parse(match.Value));
    }

    [GeneratedRegex(
        "(?<![0-9a-f])(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})(?![0-9a-f])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex IdPattern();

    // An object in the element, or in a scene input when there is none, has an expression that names the object with the
    // Id. That object is the holder.
    private readonly record struct ExpressionRead(Element? Element, CoreObject Holder, Guid Id);
}
