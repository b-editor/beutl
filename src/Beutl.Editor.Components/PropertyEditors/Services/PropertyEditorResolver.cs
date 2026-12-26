using System.Runtime.CompilerServices;
using Beutl.Api.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Services;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// Chooses each property's editor among the extensions' registrations: Match editors, then [ChoicesProvider], the exact
// type, the nearest base class, interfaces, and CoreObject; later-loaded extensions first.
internal sealed class PropertyEditorResolver(
    IReadOnlyList<PropertyEditorExtension> extensions,
    INotificationService? notifications
)
{
    // Properties are those the editor edits.
    internal sealed record ResolvedEditor(
        PropertyEditorRegistration Registration,
        INotificationService? Notifications,
        IReadOnlyList<IPropertyAdapter> Properties
    );

    private sealed class ExtensionIndex
    {
        public int Count;
        public PropertyEditorRegistration[] Match = [];
        public PropertyEditorRegistration[] Choices = [];
        public Dictionary<Type, List<PropertyEditorRegistration>> ByType = [];
        public PropertyEditorRegistration[] Interfaces = [];
        public PropertyEditorRegistration[] CoreObject = [];
    }

    private static readonly ConditionalWeakTable<IPropertyEditorContext, ResolvedEditor> s_registrations = [];
    private static readonly ConditionalWeakTable<
        IReadOnlyList<PropertyEditorRegistration>,
        ExtensionIndex
    > s_indexCache = [];
    private readonly ExtensionIndex[] _indices = BuildIndices(extensions, notifications);

    private static ExtensionIndex[] BuildIndices(
        IReadOnlyList<PropertyEditorExtension> extensions,
        INotificationService? notifications
    )
    {
        var result = new ExtensionIndex[extensions.Count];
        for (int i = 0; i < extensions.Count; i++)
        {
            result[i] = GetOrBuildIndex(RegistrationsOf(extensions[i], notifications));
        }

        return result;
    }

    private static ExtensionIndex GetOrBuildIndex(IReadOnlyList<PropertyEditorRegistration> registrations)
    {
        ExtensionIndex index = s_indexCache.GetOrCreateValue(registrations);
        int count = registrations.Count;
        if (index.Count == count)
            return index;

        lock (index)
        {
            if (index.Count == count)
                return index;

            List<PropertyEditorRegistration>? match = null;
            List<PropertyEditorRegistration>? choices = null;
            var byType = new Dictionary<Type, List<PropertyEditorRegistration>>();
            List<PropertyEditorRegistration>? interfaces = null;
            List<PropertyEditorRegistration>? coreObject = null;

            for (int i = 0; i < count; i++)
            {
                PropertyEditorRegistration r = registrations[i];
                if (r.Tier == PropertyEditorTier.Match)
                {
                    (match ??= []).Add(r);
                }
                else if (r.Tier == PropertyEditorTier.Choices)
                {
                    (choices ??= []).Add(r);
                }
                else if (r.Tier == PropertyEditorTier.Type && r.ValueType is { } vt)
                {
                    if (!byType.TryGetValue(vt, out List<PropertyEditorRegistration>? bucket))
                    {
                        bucket = [];
                        byType[vt] = bucket;
                    }
                    bucket.Add(r);

                    if (vt.IsInterface)
                        (interfaces ??= []).Add(r);
                    else if (vt == typeof(CoreObject))
                        (coreObject ??= []).Add(r);
                }
            }

            index.Match = match is null ? [] : [.. match];
            index.Choices = choices is null ? [] : [.. choices];
            index.ByType = byType;
            index.Interfaces = interfaces is null ? [] : [.. interfaces];
            index.CoreObject = coreObject is null ? [] : [.. coreObject];
            index.Count = count;
            return index;
        }
    }

    // Adds the context of each editor that takes some of adapters, Match editors first, and removes the adapters taken.
    public static void CreateContexts(
        IList<IPropertyAdapter> adapters,
        IReadOnlyList<PropertyEditorExtension> extensions,
        PropertyEditorSurface surface,
        Action<IPropertyEditorContext> add,
        INotificationService? notifications = null,
        Func<IPropertyEditorContext, bool>? accept = null
    )
    {
        // The properties each Match editor made no context for, which go on to the next candidates.
        var resolver = new PropertyEditorResolver(extensions, notifications);
        var declined = new Dictionary<PropertyEditorRegistration, HashSet<IPropertyAdapter>>();
        while (
            adapters.Count > 0
            && (
                resolver.TakeMatched(adapters, surface, declined, add, accept)
                || resolver.TakeFirst(adapters, surface, declined, add, accept)
            )
        ) { }
    }

    public static IPropertyEditorContext? CreateContext(
        IPropertyAdapter property,
        IReadOnlyList<PropertyEditorExtension> extensions,
        PropertyEditorSurface surface,
        INotificationService? notifications = null,
        Func<IPropertyEditorContext, bool>? accept = null
    )
    {
        IPropertyEditorContext? created = null;
        CreateContexts([property], extensions, surface, context => created ??= context, notifications, accept);
        return created;
    }

    // The registration that made context, or null for a context made elsewhere.
    public static ResolvedEditor? RegistrationOf(IPropertyEditorContext context) =>
        s_registrations.TryGetValue(context, out ResolvedEditor? resolved) ? resolved : null;

    // The registrations that can take property, most specific first; a list item looks at those for lists first.
    public IEnumerable<PropertyEditorRegistration> Candidates(IPropertyAdapter property, PropertyEditorSurface surface)
    {
        if (surface != PropertyEditorSurface.ListItem)
            return Candidates(property, r => Applies(r, surface));

        return Candidates(property, r => r.HasListItemControl && Applies(r, surface))
            .Concat(Candidates(property, r => !r.HasListItemControl && Applies(r, surface)));
    }

    private IEnumerable<PropertyEditorRegistration> Candidates(
        IPropertyAdapter property,
        Func<PropertyEditorRegistration, bool> filter
    )
    {
        Type type = property.PropertyType;
        if (HasChoicesProvider(property))
        {
            for (int i = _indices.Length - 1; i >= 0; i--)
            {
                foreach (PropertyEditorRegistration r in _indices[i].Choices)
                {
                    if (filter(r))
                        yield return r;
                }
            }
        }

        for (int i = _indices.Length - 1; i >= 0; i--)
        {
            if (_indices[i].ByType.TryGetValue(type, out List<PropertyEditorRegistration>? exact))
            {
                foreach (PropertyEditorRegistration r in exact)
                {
                    if (filter(r))
                        yield return r;
                }
            }
        }

        for (
            Type? baseType = type.BaseType;
            baseType != null && baseType != typeof(object) && baseType != typeof(CoreObject);
            baseType = baseType.BaseType
        )
        {
            for (int i = _indices.Length - 1; i >= 0; i--)
            {
                if (_indices[i].ByType.TryGetValue(baseType, out List<PropertyEditorRegistration>? bucket))
                {
                    foreach (PropertyEditorRegistration r in bucket)
                    {
                        if (filter(r))
                            yield return r;
                    }
                }
            }
        }

        for (int i = _indices.Length - 1; i >= 0; i--)
        {
            foreach (PropertyEditorRegistration r in _indices[i].Interfaces)
            {
                if (type.IsAssignableTo(r.ValueType!) && filter(r))
                    yield return r;
            }
        }

        if (type != typeof(CoreObject) && type.IsAssignableTo(typeof(CoreObject)))
        {
            for (int i = _indices.Length - 1; i >= 0; i--)
            {
                foreach (PropertyEditorRegistration r in _indices[i].CoreObject)
                {
                    if (filter(r))
                        yield return r;
                }
            }
        }
    }

    private static bool HasChoicesProvider(IPropertyAdapter property)
    {
        Attribute[] attrs = property.GetAttributes();
        for (int i = 0; i < attrs.Length; i++)
        {
            if (attrs[i] is ChoicesProviderAttribute)
                return true;
        }
        return false;
    }

    public static IReadOnlyList<PropertyEditorRegistration> RegistrationsOf(
        PropertyEditorExtension extension,
        INotificationService? notifications = null
    ) => ExtensionGuard.Call(extension, notifications, () => extension.Registry)?.Registrations ?? [];

    private bool TakeMatched(
        IList<IPropertyAdapter> adapters,
        PropertyEditorSurface surface,
        Dictionary<PropertyEditorRegistration, HashSet<IPropertyAdapter>> declined,
        Action<IPropertyEditorContext> add,
        Func<IPropertyEditorContext, bool>? accept
    )
    {
        IPropertyAdapter[]? remaining = null;
        for (int i = extensions.Count - 1; i >= 0; i--)
        {
            PropertyEditorRegistration[] matchRegs = _indices[i].Match;
            if (matchRegs.Length == 0)
                continue;

            PropertyEditorExtension extension = extensions[i];
            remaining ??= [.. adapters];
            // Of one extension's editors, the one that takes the earliest property goes first, as the properties are ordered.
            (PropertyEditorRegistration Registration, IPropertyAdapter[] Taken, int First)? best = null;
            foreach (PropertyEditorRegistration registration in matchRegs)
            {
                if (!Applies(registration, surface))
                    continue;

                IPropertyAdapter[] offered = declined.TryGetValue(
                    registration,
                    out HashSet<IPropertyAdapter>? turnedDown
                )
                    ? [.. remaining.Where(adapter => !turnedDown.Contains(adapter))]
                    : remaining;
                // Match is extension code; only the properties it was offered count, so CreateContexts always ends.
                IPropertyAdapter[] matched = ExtensionGuard.Call(extension, notifications, () =>
                    registration.Match!(offered).ToArray()
                ) ?? [];
                if (matched.Length == 0)
                    continue;

                IPropertyAdapter[] taken = [.. matched.Where(adapter => Array.IndexOf(offered, adapter) >= 0)];
                if (taken.Length == 0)
                    continue;

                int first = taken.Min(adapter => Array.IndexOf(remaining, adapter));
                if (best is null || first < best.Value.First)
                    best = (registration, taken, first);
            }

            if (best is { } chosen)
            {
                IPropertyEditorContext? context = Create(chosen.Registration, chosen.Taken);
                if (context is not null && (accept is null || accept(context)))
                {
                    add(context);
                    Remove(adapters, chosen.Taken);
                }
                else
                {
                    context?.Dispose();
                    Decline(declined, chosen.Registration, chosen.Taken);
                }

                return true;
            }
        }

        return false;
    }

    private bool TakeFirst(
        IList<IPropertyAdapter> adapters,
        PropertyEditorSurface surface,
        Dictionary<PropertyEditorRegistration, HashSet<IPropertyAdapter>> declined,
        Action<IPropertyEditorContext> add,
        Func<IPropertyEditorContext, bool>? accept
    )
    {
        foreach (IPropertyAdapter adapter in adapters)
        {
            bool found = false;
            foreach (PropertyEditorRegistration registration in Candidates(adapter, surface))
            {
                if (
                    declined.TryGetValue(registration, out HashSet<IPropertyAdapter>? turnedDown)
                    && turnedDown.Contains(adapter)
                )
                {
                    continue;
                }

                found = true;
                if (Create(registration, [adapter]) is { } context)
                {
                    if (accept is null || accept(context))
                    {
                        add(context);
                        break;
                    }

                    context.Dispose();
                }
            }

            if (found)
            {
                adapters.Remove(adapter);
                return true;
            }
        }

        return false;
    }

    private IPropertyEditorContext? Create(PropertyEditorRegistration registration, IPropertyAdapter[] properties)
    {
        IPropertyEditorContext? context = ExtensionGuard.Call(registration.Owner, notifications, () =>
            registration.CreateContext(properties)
        );
        if (context is null)
            return null;

        s_registrations.AddOrUpdate(context, new(registration, notifications, properties));
        if (context is PropertyEditorViewModel { Extension: null } viewModel)
            viewModel.Extension = registration.Owner;

        return context;
    }

    private static bool Applies(PropertyEditorRegistration registration, PropertyEditorSurface surface) =>
        (surface == PropertyEditorSurface.ListItem || !registration.IsListItemOnly)
        && (registration.ShowsOn?.Invoke(surface) ?? true);

    private static void Remove(IList<IPropertyAdapter> adapters, IEnumerable<IPropertyAdapter> taken)
    {
        foreach (IPropertyAdapter adapter in taken)
            adapters.Remove(adapter);
    }

    private static void Decline(
        Dictionary<PropertyEditorRegistration, HashSet<IPropertyAdapter>> declined,
        PropertyEditorRegistration registration,
        IEnumerable<IPropertyAdapter> taken
    )
    {
        if (declined.TryGetValue(registration, out HashSet<IPropertyAdapter>? turnedDown))
            turnedDown.UnionWith(taken);
        else
            declined.Add(registration, [.. taken]);
    }
}
