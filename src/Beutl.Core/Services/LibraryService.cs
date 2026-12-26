namespace Beutl.Services;

public abstract class LibraryItem
{
    protected LibraryItem(string displayName, string? description = null)
    {
        DisplayName = displayName;
        Description = description;
    }

    public string DisplayName { get; }

    public string? Description { get; }

    protected internal LibraryService? LibraryService { get; private set; }

    protected internal virtual void SetLibraryService(LibraryService libraryService)
    {
        if (LibraryService == null)
        {
            libraryService.Accepts(this);
        }

        LibraryService = libraryService;
    }
}

public sealed class MultipleTypeLibraryItem(string displayName, string? description = null)
    : LibraryItem(displayName, description)
{
    private readonly Dictionary<string, Type> _types = [];

    public IReadOnlyDictionary<string, Type> Types => _types;

    public MultipleTypeLibraryItem Bind<T>(string format)
    {
        _types[format] = typeof(T);

        return this;
    }
}

public sealed class SingleTypeLibraryItem : LibraryItem
{
    public SingleTypeLibraryItem(string format, Type implementationType, string displayName, string? description = null)
        : this(format, implementationType, displayName, description, null, null) { }

    public SingleTypeLibraryItem(
        string format,
        Type implementationType,
        string displayName,
        string? description,
        string? id,
        Func<object>? instanceFactory
    )
        : base(displayName, description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(implementationType);
        if (instanceFactory != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(id, "A configured library item needs a stable id.");
        else if (id != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(id);

        Format = format;
        ImplementationType = implementationType;
        Id = id;
        InstanceFactory = instanceFactory;
    }

    public string Format { get; }

    public Type ImplementationType { get; }

    /// <summary>The language-independent stable ID of this item, when one was given.</summary>
    public string? Id { get; }

    /// <summary>
    /// Creates the item's instance instead of the default parameterless constructor of
    /// <see cref="ImplementationType"/>, or <see langword="null"/> for a type-based item.
    /// </summary>
    public Func<object>? InstanceFactory { get; }

    public bool IsConfigured => InstanceFactory != null;

    /// <summary>Creates the instance this item adds, through its factory or its implementation type.</summary>
    public object CreateInstance()
    {
        if (InstanceFactory is not { } factory)
        {
            return Activator.CreateInstance(ImplementationType)
                ?? throw new InvalidOperationException(
                    $"Could not create an instance of {ImplementationType} for library item '{DisplayName}'."
                );
        }

        object instance = factory();
        if (!ImplementationType.IsInstanceOfType(instance))
        {
            throw new InvalidOperationException(
                $"The instance factory of library item '{Id}' returned {instance?.GetType().ToString() ?? "null"}, which is not a {ImplementationType}."
            );
        }

        return instance;
    }
}

public sealed class GroupLibraryItem(string displayName, string? description = null)
    : LibraryItem(displayName, description)
{
    private readonly List<LibraryItem> _items = [];
    private readonly object _lock = new();

    public GroupLibraryItem(string displayName, string? description, string? id)
        : this(displayName, description)
    {
        Id = id;
    }

    /// <summary>The language-independent ID of this group, if one was registered.</summary>
    public string? Id { get; private set; }

    // A copy, since a registration or an unload on another thread can change the items while they are read.
    public IReadOnlyList<LibraryItem> Items
    {
        get
        {
            lock (_lock)
            {
                return [.. _items];
            }
        }
    }

    public void Merge(IReadOnlyList<LibraryItem> items)
    {
        foreach (LibraryItem item in items)
        {
            Merge(item);
        }
    }

    public void Merge(LibraryItem item)
    {
        lock (_lock)
        {
            MergeInto(_items, item);
        }
    }

    internal static void MergeInto(List<LibraryItem> items, LibraryItem item)
    {
        if (item is GroupLibraryItem group)
        {
            IEnumerable<GroupLibraryItem> groups = items.OfType<GroupLibraryItem>();
            GroupLibraryItem? existing = group.Id == null ? null : groups.FirstOrDefault(other => other.Id == group.Id);
            existing ??= groups.FirstOrDefault(other =>
                (group.Id == null || other.Id == null) && other.DisplayName == group.DisplayName
            );

            if (existing != null)
            {
                existing.Id ??= group.Id;
                existing.Merge(group.Items);
                return;
            }
        }

        items.Add(item);
    }

    public GroupLibraryItem Add<T>(string format, string displayName, string? description = null)
    {
        lock (_lock)
        {
            _items.Add(new SingleTypeLibraryItem(format, typeof(T), displayName, description));
        }

        return this;
    }

    /// <summary>Adds an item that creates the configured instance its factory returns.</summary>
    public GroupLibraryItem AddConfigured(
        string id,
        string format,
        Type implementationType,
        string displayName,
        Func<object> instanceFactory,
        string? description = null
    )
    {
        return AddConfigured(
            new SingleTypeLibraryItem(format, implementationType, displayName, description, id, instanceFactory)
        );
    }

    public GroupLibraryItem AddConfigured(SingleTypeLibraryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_lock)
        {
            _items.Add(item);
        }

        return this;
    }

    public GroupLibraryItem AddMultiple(string displayName, Action<MultipleTypeLibraryItem> action)
    {
        return AddMultiple(displayName, null, action);
    }

    public GroupLibraryItem AddMultiple(string displayName, string? description, Action<MultipleTypeLibraryItem> action)
    {
        var item = new MultipleTypeLibraryItem(displayName, description);
        action(item);
        lock (_lock)
        {
            _items.Add(item);
        }

        return this;
    }

    public GroupLibraryItem AddGroup(string displayName, string? description, Action<GroupLibraryItem> action)
    {
        return AddGroup(displayName, description, null, action);
    }

    /// <summary>Adds a subgroup with a language-independent ID. Groups without IDs can still merge by display name.</summary>
    public GroupLibraryItem AddGroup(
        string displayName,
        string? description,
        string? id,
        Action<GroupLibraryItem> action
    )
    {
        var item = new GroupLibraryItem(displayName, description, id);
        action(item);
        Merge(item);

        return this;
    }

    public GroupLibraryItem AddGroup(string displayName, Action<GroupLibraryItem> action)
    {
        return AddGroup(displayName, null, action);
    }

    internal void SetIdIfUnset(string? id)
    {
        Id ??= id;
    }

    internal void MutateItems(Action<List<LibraryItem>> action)
    {
        lock (_lock)
        {
            action(_items);
        }
    }

    protected internal override void SetLibraryService(LibraryService libraryService)
    {
        base.SetLibraryService(libraryService);
        lock (_lock)
        {
            foreach (LibraryItem item in _items)
            {
                item.SetLibraryService(libraryService);
            }
        }
    }

    internal bool RemoveUnloaded(Type[] types)
    {
        lock (_lock)
        {
            return LibraryService.RemoveUnloaded(_items, types);
        }
    }
}

public static class KnownLibraryItemFormats
{
    public const string EngineObject = "Beutl.Engine.EngineObject";
    public const string GraphNode = "Beutl.NodeGraph.GraphNode";
    public const string Drawable = "Beutl.Graphics.Drawable";
    public const string Sound = "Beutl.Audio.Sound";
    public const string Transform = "Beutl.Graphics.Transformation.Transform";
    public const string FilterEffect = "Beutl.Graphics.Effects.FilterEffect";
    public const string AudioEffect = "Beutl.Audio.Effects.AudioEffect";
    public const string Brush = "Beutl.Media.Brush";
    public const string Easing = "Beutl.Animation.Easings.Easing";
    public const string Geometry = "Beutl.Media.Geometry";
    public const string Pen = "Beutl.Media.Pen";
    public const string ClipTransition = "Beutl.Graphics.Transitions.ClipTransition";
}

/// <summary>Language-independent IDs for the built-in library groups and categories.</summary>
public static class KnownLibraryGroupIds
{
    public const string ThreeD = "Beutl.Library.ThreeD";
    public const string AudioVisualizer = "Beutl.Library.AudioVisualizer";
    public const string Transform = "Beutl.Library.Transform";

    public const string ClipTransition = "Beutl.Library.ClipTransition";
    public const string ClipTransitionFadesAndDissolves = ClipTransition + ".FadesAndDissolves";
    public const string ClipTransitionWipes = ClipTransition + ".Wipes";
    public const string ClipTransitionMotion = ClipTransition + ".Motion";
    public const string ClipTransitionStylized = ClipTransition + ".Stylized";

    public const string FilterEffect = "Beutl.Library.FilterEffect";
    public const string FilterEffectBlurAndSharpen = FilterEffect + ".BlurAndSharpen";
    public const string FilterEffectColorCorrection = FilterEffect + ".ColorCorrection";
    public const string FilterEffectLightAndShadow = FilterEffect + ".LightAndShadow";
    public const string FilterEffectMaskingAndKeying = FilterEffect + ".MaskingAndKeying";
    public const string FilterEffectTransformAndDistort = FilterEffect + ".TransformAndDistort";
    public const string FilterEffectTimeAndAnimation = FilterEffect + ".TimeAndAnimation";
    public const string FilterEffectStylize = FilterEffect + ".Stylize";
    public const string FilterEffectCompositing = FilterEffect + ".Compositing";
    public const string FilterEffectScriptAndNodes = FilterEffect + ".ScriptAndNodes";

    public const string AudioEffect = "Beutl.Library.AudioEffect";
    public const string AudioEffectEqAndCleanup = AudioEffect + ".EqAndCleanup";
    public const string AudioEffectDynamics = AudioEffect + ".Dynamics";
    public const string AudioEffectTimeAndPitch = AudioEffect + ".TimeAndPitch";
    public const string AudioEffectDelayAndModulation = AudioEffect + ".DelayAndModulation";
}

public sealed class LibraryService : IDisposable
{
    private readonly List<LibraryItem> _items = [];
    private readonly Dictionary<string, HashSet<Type>> _formatToType = [];
    private readonly Dictionary<LibraryItem, LibraryItemRegistration> _owners = [];
    private readonly object _lock = new();

    public LibraryService()
    {
        TypeUnloadNotifier.TypesUnloading += Unregister;
    }

    public void Dispose()
    {
        TypeUnloadNotifier.TypesUnloading -= Unregister;
    }

    // A copy, since a registration or an unload on another thread can change the items while they are read.
    public IReadOnlyList<LibraryItem> Items
    {
        get
        {
            lock (_lock)
            {
                return [.. _items];
            }
        }
    }

    /// <summary>
    /// Raised after items are registered or unregistered, on the thread that changed them.
    /// </summary>
    public event EventHandler? ItemsChanged;

    public IReadOnlySet<Type> GetTypesFromFormat(string format)
    {
        lock (_lock)
        {
            return _formatToType.TryGetValue(format, out HashSet<Type>? types) ? types.ToHashSet() : [];
        }
    }

    /// <summary>
    /// The items the library lists for <paramref name="format"/>, including the items inside groups and
    /// configured items that share a type, in the library's order.
    /// </summary>
    public IReadOnlyList<LibraryItem> GetItemsFromFormat(string format)
    {
        lock (_lock)
        {
            var items = new List<LibraryItem>();
            Collect(_items, format, items);
            return items;
        }

        static void Collect(IReadOnlyList<LibraryItem> source, string format, List<LibraryItem> result)
        {
            foreach (LibraryItem item in source)
            {
                if (item is SingleTypeLibraryItem single && single.Format == format)
                {
                    result.Add(single);
                }
                else if (item is MultipleTypeLibraryItem multiple && multiple.Types.ContainsKey(format))
                {
                    result.Add(multiple);
                }
                else if (item is GroupLibraryItem group)
                {
                    Collect(group.Items, format, result);
                }
            }
        }
    }

    private void Register(LibraryItem item)
    {
        var items = new[] { item };
        lock (_lock)
        {
            ValidateIncomingItems(items, null);
            InsertItemLocked(_items, item, null);
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Register<T>(string format, string displayName, string? description = null)
    {
        Register(new SingleTypeLibraryItem(format, typeof(T), displayName, description));
    }

    public void AddMultiple(string displayName, Action<MultipleTypeLibraryItem> action)
    {
        AddMultiple(displayName, null, action);
    }

    public void AddMultiple(string displayName, string? description, Action<MultipleTypeLibraryItem> action)
    {
        var item = new MultipleTypeLibraryItem(displayName, description);
        action(item);
        Register(item);
    }

    public void RegisterGroup(string displayName, string? description, Action<GroupLibraryItem> action)
    {
        RegisterGroup(displayName, description, null, action);
    }

    /// <summary>Registers a group with a language-independent ID. Groups without IDs can still merge by display name.</summary>
    public void RegisterGroup(string displayName, string? description, string? id, Action<GroupLibraryItem> action)
    {
        var item = new GroupLibraryItem(displayName, description, id);
        action(item);
        Register(item);
    }

    public void RegisterGroup(string displayName, Action<GroupLibraryItem> action)
    {
        RegisterGroup(displayName, null, action);
    }

    /// <summary>
    /// Registers a set of items as one registration. Only this registration's items can be replaced or
    /// removed through the returned handle; items of other registrations, built-in items and legacy
    /// registrations stay untouched.
    /// </summary>
    public LibraryItemRegistration RegisterItems(IEnumerable<LibraryItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        LibraryItem[] array = items.ToArray();
        var registration = new LibraryItemRegistration(this);
        lock (_lock)
        {
            ValidateIncomingItems(array, registration);
            foreach (LibraryItem item in array)
            {
                InsertItemLocked(_items, item, registration);
            }
        }

        if (array.Length > 0)
        {
            ItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        return registration;
    }

    internal void ReplaceItems(LibraryItemRegistration registration, IEnumerable<LibraryItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        LibraryItem[] array = items.ToArray();
        var groupSnapshots = new List<(GroupLibraryItem Group, LibraryItem[] Children)>();
        bool removed;
        lock (_lock)
        {
            ValidateIncomingItems(array, registration);
            CaptureGroups(array, groupSnapshots);
            removed = RemoveOwnedLocked(registration);
            RestoreGroups(groupSnapshots);
            foreach (LibraryItem item in array)
            {
                InsertItemLocked(_items, item, registration);
            }
        }

        if (removed || array.Length > 0)
        {
            ItemsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static void CaptureGroups(
        IEnumerable<LibraryItem> items,
        List<(GroupLibraryItem Group, LibraryItem[] Children)> snapshots
    )
    {
        foreach (LibraryItem item in items)
        {
            if (item is GroupLibraryItem group)
            {
                LibraryItem[] children = [.. group.Items];
                snapshots.Add((group, children));
                CaptureGroups(children, snapshots);
            }
        }
    }

    private static void RestoreGroups(List<(GroupLibraryItem Group, LibraryItem[] Children)> snapshots)
    {
        foreach ((GroupLibraryItem group, LibraryItem[] children) in snapshots)
        {
            group.MutateItems(list =>
            {
                list.Clear();
                list.AddRange(children);
            });
        }
    }

    internal void RemoveItems(LibraryItemRegistration registration)
    {
        bool removed;
        lock (_lock)
        {
            removed = RemoveOwnedLocked(registration);
        }

        if (removed)
        {
            ItemsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ValidateIncomingItems(IReadOnlyList<LibraryItem> items, LibraryItemRegistration? owner)
    {
        var existingIds = new Dictionary<string, SingleTypeLibraryItem>(StringComparer.Ordinal);
        var existingItems = new HashSet<LibraryItem>();
        var incomingIds = new HashSet<string>(StringComparer.Ordinal);
        var incomingItems = new HashSet<LibraryItem>();
        Collect(_items);
        CollectIncoming(items);

        void Collect(IReadOnlyList<LibraryItem> source)
        {
            foreach (LibraryItem item in source)
            {
                if (
                    owner != null
                    && _owners.TryGetValue(item, out LibraryItemRegistration? itemOwner)
                    && ReferenceEquals(itemOwner, owner)
                )
                {
                    if (item is GroupLibraryItem ownedGroup)
                    {
                        Collect(ownedGroup.Items);
                    }

                    continue;
                }

                existingItems.Add(item);
                if (item is GroupLibraryItem group)
                {
                    Collect(group.Items);
                }
                else if (item is SingleTypeLibraryItem { Id: { } id } single)
                {
                    existingIds.TryAdd(id, single);
                }
            }
        }

        void CollectIncoming(IReadOnlyList<LibraryItem> source)
        {
            foreach (LibraryItem item in source)
            {
                if (owner != null)
                {
                    if (existingItems.Contains(item))
                    {
                        throw new InvalidOperationException(
                            $"The library item '{item.DisplayName}' is already registered in the library."
                        );
                    }

                    if (!incomingItems.Add(item))
                    {
                        throw new InvalidOperationException(
                            $"The library item '{item.DisplayName}' is added twice in the same registration."
                        );
                    }
                }

                if (item is GroupLibraryItem group)
                {
                    CollectIncoming(group.Items);
                }
                else if (item is SingleTypeLibraryItem { Id: { } id } single)
                {
                    if (!incomingIds.Add(id))
                    {
                        throw new InvalidOperationException(
                            $"The library already has an item, or this registration adds one, with the stable id '{id}'."
                        );
                    }

                    if (existingIds.TryGetValue(id, out SingleTypeLibraryItem? existing))
                    {
                        throw new InvalidOperationException(
                            $"The library already has an item with the stable id '{id}' ('{existing.DisplayName}')."
                        );
                    }
                }
            }
        }
    }

    private void InsertItemLocked(List<LibraryItem> target, LibraryItem item, LibraryItemRegistration? owner)
    {
        item.SetLibraryService(this);
        // A retained item already has this library, so SetLibraryService skips Accepts; add its types on every insert.
        AcceptItemTree(item);
        if (item is GroupLibraryItem group)
        {
            GroupLibraryItem? existing =
                group.Id == null
                    ? null
                    : target.OfType<GroupLibraryItem>().FirstOrDefault(other => other.Id == group.Id);
            existing ??= target
                .OfType<GroupLibraryItem>()
                .FirstOrDefault(other =>
                    (group.Id == null || other.Id == null) && other.DisplayName == group.DisplayName
                );

            if (existing != null)
            {
                if (ReferenceEquals(existing, group))
                {
                    if (owner != null)
                        TrackOwner(group, owner);
                    return;
                }

                existing.SetIdIfUnset(group.Id);
                existing.MutateItems(list =>
                {
                    foreach (LibraryItem child in group.Items)
                    {
                        InsertItemLocked(list, child, owner);
                    }
                });
                return;
            }

            target.Add(item);
            if (owner != null)
            {
                TrackOwner(item, owner);
            }

            return;
        }

        target.Add(item);
        if (owner != null)
        {
            _owners[item] = owner;
        }
    }

    private void AcceptItemTree(LibraryItem item)
    {
        if (item is GroupLibraryItem group)
        {
            foreach (LibraryItem child in group.Items)
                AcceptItemTree(child);
        }
        else
        {
            Accepts(item);
        }
    }

    private void TrackOwner(LibraryItem item, LibraryItemRegistration owner)
    {
        _owners[item] = owner;
        if (item is GroupLibraryItem group)
        {
            foreach (LibraryItem child in group.Items)
            {
                TrackOwner(child, owner);
            }
        }
    }

    private bool RemoveOwnedLocked(LibraryItemRegistration owner)
    {
        bool removed = RemoveOwned(_items, owner);
        if (removed)
        {
            PruneOwnerMapLocked();
            RebuildFormatTypesLocked();
        }

        return removed;
    }

    private bool RemoveOwned(List<LibraryItem> items, LibraryItemRegistration owner)
    {
        bool removed = false;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            LibraryItem item = items[i];
            if (item is GroupLibraryItem group)
            {
                bool owned =
                    _owners.TryGetValue(group, out LibraryItemRegistration? itemOwner)
                    && ReferenceEquals(itemOwner, owner);
                bool changed = false;
                group.MutateItems(list => changed = RemoveOwned(list, owner));
                if (owned || changed)
                {
                    if (group.Items.Count == 0)
                    {
                        items.RemoveAt(i);
                        _owners.Remove(group);
                        removed = true;
                    }
                    else
                    {
                        if (owned)
                        {
                            _owners.Remove(group);
                        }

                        removed |= changed;
                    }
                }
            }
            else if (
                _owners.TryGetValue(item, out LibraryItemRegistration? itemOwner) && ReferenceEquals(itemOwner, owner)
            )
            {
                items.RemoveAt(i);
                _owners.Remove(item);
                removed = true;
            }
        }

        return removed;
    }

    private void PruneOwnerMapLocked()
    {
        var remaining = new HashSet<LibraryItem>();
        Collect(_items);
        foreach (LibraryItem item in _owners.Keys.ToArray())
        {
            if (!remaining.Contains(item))
            {
                _owners.Remove(item);
            }
        }

        void Collect(IReadOnlyList<LibraryItem> source)
        {
            foreach (LibraryItem item in source)
            {
                if (item is GroupLibraryItem group)
                {
                    remaining.Add(item);
                    Collect(group.Items);
                }
                else
                {
                    remaining.Add(item);
                }
            }
        }
    }

    private void RebuildFormatTypesLocked()
    {
        _formatToType.Clear();
        Collect(_items);

        void Collect(IReadOnlyList<LibraryItem> source)
        {
            foreach (LibraryItem item in source)
            {
                if (item is SingleTypeLibraryItem single)
                {
                    GetHashSet(single.Format).Add(single.ImplementationType);
                }
                else if (item is MultipleTypeLibraryItem multiple)
                {
                    foreach ((string format, Type type) in multiple.Types)
                    {
                        GetHashSet(format).Add(type);
                    }
                }
                else if (item is GroupLibraryItem group)
                {
                    Collect(group.Items);
                }
            }
        }
    }

    /// <summary>Finds the item with the given stable ID, including inside groups.</summary>
    public LibraryItem? FindItem(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_lock)
        {
            return FindById(_items, id);
        }

        static LibraryItem? FindById(IReadOnlyList<LibraryItem> source, string id)
        {
            for (int i = 0; i < source.Count; i++)
            {
                LibraryItem item = source[i];
                if (
                    item is SingleTypeLibraryItem { Id: { } itemId }
                    && string.Equals(itemId, id, StringComparison.Ordinal)
                )
                {
                    return item;
                }

                if (item is GroupLibraryItem group && FindById(group.Items, id) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>Creates the instance of the item with <paramref name="itemId"/>, or of <paramref name="type"/> when none does.</summary>
    public object CreateInstance(string? itemId, Type type) => LibraryItemFactory.CreateInstance(this, itemId, type);

    private HashSet<Type> GetHashSet(string format)
    {
        if (_formatToType.TryGetValue(format, out HashSet<Type>? hashset))
        {
            return hashset;
        }
        else
        {
            hashset = [];
            _formatToType.Add(format, hashset);
            return hashset;
        }
    }

    internal void Accepts(LibraryItem item)
    {
        if (item is SingleTypeLibraryItem single)
        {
            HashSet<Type> hashset = GetHashSet(single.Format);
            hashset.Add(single.ImplementationType);
        }
        else if (item is MultipleTypeLibraryItem multiple)
        {
            foreach ((string format, Type type) in multiple.Types)
            {
                HashSet<Type> hashset = GetHashSet(format);
                hashset.Add(type);
            }
        }
    }

    public LibraryItem? FindItem(Type type)
    {
        static LibraryItem? Find(IReadOnlyList<LibraryItem> list, Type type)
        {
            for (int i = 0; i < list.Count; i++)
            {
                LibraryItem item = list[i];

                if (item is SingleTypeLibraryItem single && single.ImplementationType == type)
                {
                    return single;
                }
                else if (item is MultipleTypeLibraryItem multi && multi.Types.Values.Contains(type))
                {
                    return multi;
                }
                else if (item is GroupLibraryItem group)
                {
                    LibraryItem? result = Find(group.Items, type);
                    if (result != null)
                    {
                        return result;
                    }
                }
            }

            return null;
        }

        lock (_lock)
        {
            return Find(_items, type);
        }
    }

    // Removes the items whose types unload, also from groups, and the groups that removing them leaves empty.
    internal static bool RemoveUnloaded(List<LibraryItem> items, Type[] types)
    {
        bool removed = false;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            bool remove;
            if (items[i] is GroupLibraryItem group)
            {
                bool changed = group.RemoveUnloaded(types);
                removed |= changed;
                remove = changed && group.Items.Count == 0;
            }
            else
            {
                remove = items[i] switch
                {
                    SingleTypeLibraryItem single => types.Contains(single.ImplementationType),
                    MultipleTypeLibraryItem multi => multi.Types.Values.Any(types.Contains),
                    _ => false,
                };
            }

            if (remove)
            {
                items.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private void Unregister(Type[] types)
    {
        bool removed;
        lock (_lock)
        {
            removed = RemoveUnloaded(_items, types);

            foreach (HashSet<Type> hashSet in _formatToType.Values)
            {
                removed |= hashSet.RemoveWhere(t => types.Contains(t)) > 0;
            }

            if (removed)
            {
                PruneOwnerMapLocked();
            }
        }

        if (removed)
        {
            ItemsChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

public static class LibraryItemFactory
{
    /// <summary>
    /// Creates a library item's configured instance by its stable ID when it is still registered, or a
    /// default instance of <paramref name="type"/> otherwise.
    /// </summary>
    public static object CreateInstance(LibraryService? library, string? itemId, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        SingleTypeLibraryItem? item = string.IsNullOrWhiteSpace(itemId)
            ? null
            : library?.FindItem(itemId) as SingleTypeLibraryItem;
        return CreateInstance(item, type);
    }

    internal static object CreateInstance(SingleTypeLibraryItem? item, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (item is { IsConfigured: true } && type.IsAssignableFrom(item.ImplementationType))
            return item.CreateInstance();

        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"Could not create an instance of {type}.");
    }
}
