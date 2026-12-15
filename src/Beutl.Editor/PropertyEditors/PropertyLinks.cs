using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.PropertyEditors;

// A property is linked to another one when its expression only reads that one, as "Link to another property" writes it.
// Its value is the other's, so an edit of it belongs to the property at the end of its links.
internal static class PropertyLinks
{
    public static bool IsLinked(IProperty? property) => TryGetLink(property, out _, out _);

    // The property an edit of property changes: the one at the end of its links, or itself when it has none. Null when
    // the links lead out of its scene, to nothing, to another type of value or back to one of them.
    public static IProperty? FindEdited(IProperty property) => Walk(property, null, null, out _);

    // FindEdited now, and again whenever the expression of a property on the way changes or an object they name comes
    // or goes.
    public static IObservable<IProperty?> ObserveEdited(IProperty property)
    {
        return Observable.Create<IProperty?>(observer =>
        {
            var serial = new SerialDisposable();
            bool disposed = false;

            void Update()
            {
                if (disposed) return;

                var properties = new List<IProperty>();
                var objectIds = new HashSet<Guid>();
                IProperty? edited = Walk(property, properties, objectIds, out IHierarchicalRoot? root);

                var watch = new CompositeDisposable();
                foreach (IProperty passed in properties)
                {
                    if (passed.GetOwnerObject() is { } owner
                        && PropertyAdapterFactory.CreateAdapter(passed, owner) is IExpressionPropertyAdapter adapter)
                    {
                        watch.Add(adapter.ObserveExpression.Skip(1).Subscribe(_ => Update()));
                    }
                }

                if (objectIds.Count > 0 && root is not null)
                {
                    void OnAttached(object? sender, IHierarchical descendant)
                    {
                        if (descendant is ICoreObject obj && objectIds.Contains(obj.Id.Value))
                            Update();
                    }

                    void OnDetached(object? sender, IHierarchical descendant)
                    {
                        if (descendant is ICoreObject obj && objectIds.Contains(obj.Id.Value))
                            Update();
                    }

                    root.DescendantAttached += OnAttached;
                    root.DescendantDetached += OnDetached;
                    watch.Add(Disposable.Create(() =>
                    {
                        root.DescendantAttached -= OnAttached;
                        root.DescendantDetached -= OnDetached;
                    }));
                }

                if (disposed)
                {
                    watch.Dispose();
                    return;
                }

                serial.Disposable = watch;
                observer.OnNext(edited);
            }

            Update();
            return Disposable.Create(() =>
            {
                disposed = true;
                serial.Dispose();
            });
        }).DistinctUntilChanged<IProperty?>(ReferenceEqualityComparer.Instance);
    }

    private static IProperty? Walk(
        IProperty property, List<IProperty>? onTheWay, HashSet<Guid>? namedIds, out IHierarchicalRoot? root)
    {
        root = (property.GetOwnerObject() as IHierarchical)?.FindHierarchicalRoot() ?? BeutlApplication.Current;
        var passed = new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        IProperty current = property;
        while (true)
        {
            if (!passed.Add(current))
                return null;
            onTheWay?.Add(current);

            if (!TryGetLink(current, out Guid objectId, out string? propertyName))
                return current;

            namedIds?.Add(objectId);

            if (current.GetOwnerObject() is not IHierarchical anchor)
                return null;

            ICoreObject rootObject = anchor.FindHierarchicalRoot() as ICoreObject ?? BeutlApplication.Current;
            var lookup = new PropertyLookup(rootObject, anchor);
            if (lookup.FindById(objectId) is not CoreObject owner)
                return null;

            IProperty? next = PropertyLookup.FindProperty(owner, propertyName);
            if (next is null || next.ValueType != current.ValueType)
                return null;

            Scene? currentScene = (current.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true);
            Scene? nextScene = (next.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true);
            if (!ReferenceEquals(currentScene, nextScene))
                return null;

            current = next;
        }
    }

    private static bool TryGetLink(
        IProperty? property, out Guid objectId, [NotNullWhen(true)] out string? propertyName)
    {
        objectId = default;
        propertyName = null;
        if (property is not IExpressionProperty { HasExpression: true, Expression: { } expression })
            return false;

        if (expression is IReferenceExpression reference)
        {
            if (!reference.HasPropertyPath)
                return false;
            objectId = reference.ObjectId;
            propertyName = reference.PropertyPath;
            return true;
        }

        return PropertyPaths.TryParseGetPropertyCode(
            expression.ExpressionString, property.ValueType, out objectId, out propertyName);
    }
}
