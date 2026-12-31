using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.NodeGraph;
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

    // FindEdited for a command on the object as a whole. Null as well while an expression gives the value, which would hide
    // the edit, or while the element that the links lead to is locked.
    public static IProperty<T>? FindEditable<T>(IProperty<T> property)
        => FindEdited(property) is IProperty<T> edited
            && edited is not IExpressionProperty { HasExpression: true }
            && ElementEditability.IsEditable((edited.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true))
                ? edited
                : null;

    // The property the link of property names, or null when it has no link or the link leads nowhere.
    public static IProperty? FindFollowed(IProperty property)
        => TryFollow(property, null, out IProperty? next) ? next : null;

    // The Id of the object whose property the link of property names, which may be gone, or null when it has no link.
    public static Guid? FindLinkedObjectId(IProperty property)
        => TryGetLink(property, out Guid objectId, out _) ? objectId : null;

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

            if (!TryFollow(current, namedIds, out IProperty? next))
                return current;
            if (next is null)
                return null;

            current = next;
        }
    }

    // Follows one link of current, noting the object it names for observers. False when it has no link.
    private static bool TryFollow(IProperty current, HashSet<Guid>? namedIds, out IProperty? next)
    {
        next = null;
        if (!TryGetLink(current, out Guid objectId, out string? propertyName))
            return false;

        namedIds?.Add(objectId);

        if (current.GetOwnerObject() is not IHierarchical anchor)
            return true;

        ICoreObject rootObject = anchor.FindHierarchicalRoot() as ICoreObject ?? BeutlApplication.Current;
        var lookup = new PropertyLookup(rootObject, anchor);
        if (lookup.FindById(objectId) is not CoreObject owner)
            return true;

        IProperty? found = PropertyLookup.FindProperty(owner, propertyName);
        if (found is null || found.ValueType != current.ValueType)
            return true;

        Scene? currentScene = (current.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true);
        Scene? nextScene = (found.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true);
        if (!ReferenceEquals(currentScene, nextScene))
            return true;

        next = found;
        return true;
    }

    internal static bool TryGetLink(
        IProperty? property, out Guid objectId, [NotNullWhen(true)] out string? propertyName)
    {
        objectId = default;
        propertyName = null;
        if (property is not IExpressionProperty { HasExpression: true, Expression: { } expression })
            return false;

        // A node has a port for every input of its scene. One without a wire gives the value to nothing.
        if (property.GetOwnerObject() is ISceneInputPort { IsConnected: false })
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
