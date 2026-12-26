using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// An element file as read for a comparison.
internal sealed record ElementFile(string Path, Guid Id, JsonObject Root)
{
    public static ElementFile? TryRead(string path, byte[] bytes) =>
        PersistedJson.TryParseProjectFile(bytes) is { } root && PersistedJson.TryGetId(root, out Guid id)
            ? new ElementFile(path, id, root)
            : null;
}

// What a list shows of an element: its name, layer, range and accent color.
internal sealed record ElementSummary(string Name, int Layer, MediaTime Start, MediaTime Length, Color AccentColor)
{
    public static ElementSummary Read(JsonObject root)
    {
        string? name = PersistedJson.GetString(root, nameof(Element.Name));
        if (string.IsNullOrEmpty(name))
        {
            name =
                root[nameof(Element.Objects)] is JsonArray { Count: > 0 } objects
                && objects[0] is JsonObject first
                && PersistedType.Of(first, null).Type is { } type
                    ? TypeDisplayHelpers.GetLocalizedName(type)
                    : Strings.VersionChange_Element;
        }

        PersistedRange range = PersistedValues.ReadRange(root, nameof(Element.Start), nameof(Element.Length));
        return new ElementSummary(
            name,
            PersistedJson.TryReadValue(root[nameof(Element.ZIndex)], typeof(int), out object? layer)
            && layer is int zIndex
                ? zIndex
                : 0,
            range.Start,
            range.Length,
            ReadColor(root[nameof(Element.AccentColor)])
                ?? ReadColor(PersistedMembers.GetDefaults(typeof(Element))?[nameof(Element.AccentColor)])
                ?? default
        );
    }

    public ElementChanges ToChanges(ElementFile file, ElementChangeStatus status, IReadOnlyList<ProjectChange> items) =>
        new(file.Id, status, Name, file.Path, Layer, Start, Length, AccentColor, items);

    private static Color? ReadColor(JsonNode? node) =>
        PersistedJson.TryReadValue(node, typeof(Color), out object? value) && value is Color color ? color : null;
}

// Classifies the difference between two versions of an element file into edits: moves and trims of the element, its
// settings, and changes to its objects, animations, key frames, expressions and node graphs.
internal sealed partial class ElementChangeClassifier
{
    // Between the names of a path, as in "Rectangle › Fill › Color".
    internal const string PathSeparator = " › ";

    private const string StartKey = nameof(Element.Start);
    private const string LengthKey = nameof(Element.Length);
    private const string ZIndexKey = nameof(Element.ZIndex);
    private const string DurationKey = nameof(TimeRange.Duration);
    private const string NameKey = nameof(Element.Name);
    private const string EnterTransitionKey = nameof(Element.EnterTransition);
    private const string ExitTransitionKey = nameof(Element.ExitTransition);
    private const string AnimationsKey = "Animations";
    private const string ExpressionsKey = "Expressions";
    private const string KeyFramesKey = nameof(KeyFrameAnimation<object>.KeyFrames);
    private const string UseGlobalClockKey = nameof(KeyFrameAnimation<object>.UseGlobalClock);
    private const string KeyTimeKey = nameof(KeyFrame.KeyTime);
    private const string EasingKey = nameof(KeyFrame.Easing);
    private const string ValueKey = nameof(KeyFrame<object>.Value);

    private readonly List<ProjectChange> _items = [];

    private ElementChangeClassifier() { }

    // The changes between the two versions of an element; null when there are none. A side that is null does not
    // have the element.
    public static ElementChanges? Classify(ElementFile? oldFile, ElementFile? newFile)
    {
        ElementFile file = newFile ?? oldFile ?? throw new ArgumentException("Neither side has the element.");
        ElementSummary summary = ElementSummary.Read(file.Root);
        if (oldFile is null || newFile is null)
        {
            bool added = oldFile is null;
            var item = new ProjectChange(
                added ? ProjectChangeKind.ElementAdded : ProjectChangeKind.ElementRemoved,
                added ? Strings.VersionChange_ElementAdded : Strings.VersionChange_ElementRemoved,
                Path: null,
                OldValue: null,
                NewValue: null,
                Time: summary.Start,
                ObjectPath: [],
                PropertyName: null
            );
            return summary.ToChanges(file, added ? ElementChangeStatus.Added : ElementChangeStatus.Removed, [item]);
        }

        var classifier = new ElementChangeClassifier();
        classifier.CompareElement(oldFile.Root, newFile.Root);
        return classifier._items.Count == 0
            ? null
            : summary.ToChanges(file, ElementChangeStatus.Modified, ProjectChangeFolding.Fold(classifier._items));
    }

    private void CompareElement(JsonObject oldRoot, JsonObject newRoot)
    {
        PersistedRange oldRange = PersistedValues.ReadRange(oldRoot, StartKey, LengthKey);
        PersistedRange newRange = PersistedValues.ReadRange(newRoot, StartKey, LengthKey);
        CompareTiming(oldRoot, newRoot, oldRange, newRange);

        Type elementType = PersistedType.Of(newRoot, typeof(Element)).Type ?? typeof(Element);
        var frame = new Frame([], [], elementType, oldRange.Start, newRange.Start);
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldRoot, newRoot, elementType)
        )
        {
            switch (name)
            {
                case PersistedJson.IdKey
                or PersistedJson.TypeKey
                or StartKey
                or LengthKey
                or ZIndexKey
                or FileFormat.MinAppVersionKey
                or FileFormat.AppVersionKey:
                    break;
                case EnterTransitionKey or ExitTransitionKey:
                    // Element.Serialize writes a transition only when there is one, so a missing one is an empty slot.
                    CompareValues(
                        frame,
                        name,
                        PersistedJson.Get(oldRoot, oldKey),
                        PersistedJson.Get(newRoot, newKey),
                        ProjectChangeKind.PropertyChanged
                    );
                    break;
                case MarkersKey:
                    // Element.Serialize writes the markers only when there are any, so a missing list is an empty one.
                    CompareMarkers(
                        oldRoot,
                        newRoot,
                        PersistedJson.Get(oldRoot, oldKey) as JsonArray ?? [],
                        PersistedJson.Get(newRoot, newKey) as JsonArray ?? [],
                        oldRange.Start,
                        newRange.Start
                    );
                    break;
                default:
                    CompareMember(
                        frame,
                        name,
                        oldRoot,
                        oldKey,
                        newRoot,
                        newKey,
                        ProjectChangeKind.ElementSettingChanged
                    );
                    break;
            }
        }
    }

    // Start, Length and ZIndex become moves and trims. A trim of the start keeps the end where it was.
    private void CompareTiming(JsonObject oldRoot, JsonObject newRoot, PersistedRange oldRange, PersistedRange newRange)
    {
        RangeChange change = PersistedValues.Compare(oldRange, newRange);
        if (change.Start && !change.End)
        {
            AddTiming(
                ProjectChangeKind.Trimmed,
                Strings.VersionChange_TrimmedStart,
                StartKey,
                ChangeValueFormatter.Time(oldRange.Start),
                ChangeValueFormatter.Time(newRange.Start),
                newRange.Start
            );
        }
        else
        {
            if (change.Start)
            {
                AddTiming(
                    ProjectChangeKind.Moved,
                    Strings.VersionChange_Moved,
                    StartKey,
                    ChangeValueFormatter.Time(oldRange.Start),
                    ChangeValueFormatter.Time(newRange.Start),
                    newRange.Start
                );
            }

            if (change.End && (!change.Start || change.Length))
            {
                // The end is exclusive; the view seeks to the frame before it.
                AddTiming(
                    ProjectChangeKind.Trimmed,
                    Strings.VersionChange_TrimmedEnd,
                    LengthKey,
                    ChangeValueFormatter.Time(oldRange.Length),
                    ChangeValueFormatter.Time(newRange.Length),
                    newRange.End
                );
            }
        }

        if (!PersistedValues.Match(oldRoot[ZIndexKey], newRoot[ZIndexKey], typeof(int)))
        {
            AddTiming(
                ProjectChangeKind.Moved,
                Strings.VersionChange_MovedToLayer,
                ZIndexKey,
                ChangeValueFormatter.Format(oldRoot[ZIndexKey], typeof(int)),
                ChangeValueFormatter.Format(newRoot[ZIndexKey], typeof(int)),
                newRange.Start
            );
        }
    }

    // oldKey and newKey are where each side holds the member, under its name or a former one; null where a side does
    // not hold it.
    private void CompareMember(
        Frame frame,
        string name,
        JsonObject oldObject,
        string? oldKey,
        JsonObject newObject,
        string? newKey,
        ProjectChangeKind valueKind
    )
    {
        JsonNode? oldNode = PersistedJson.Get(oldObject, oldKey);
        JsonNode? newNode = PersistedJson.Get(newObject, newKey);
        if (
            name is AnimationsKey or ExpressionsKey
            && (oldNode is null or JsonObject)
            && (newNode is null or JsonObject)
        )
        {
            if (name == AnimationsKey)
            {
                CompareAnimations(frame, oldNode as JsonObject, newNode as JsonObject);
            }
            else
            {
                CompareExpressions(frame, oldNode as JsonObject, newNode as JsonObject);
            }
        }
        else if (oldKey is not null && newKey is not null)
        {
            CompareValues(frame, name, oldNode, newNode, valueKind);
        }
        else if (newKey is not null)
        {
            CompareAddedMember(frame, name, newNode, valueKind);
        }

        // A member that only the old side has is one that the build which wrote the new side does not save.
    }

    // A build saves every property it has, so a member that only the new side has was written by a build that added
    // it. It is an edit only when it holds something other than what a fresh object holds.
    private void CompareAddedMember(Frame frame, string name, JsonNode? newNode, ProjectChangeKind valueKind)
    {
        if (
            frame.OwnerType is { } type
            && PersistedMembers.GetDefaults(type) is { } defaults
            && defaults.TryGetPropertyValue(name, out JsonNode? defaultNode)
            && !PersistedJson.Equal(defaultNode, newNode, ignoreIds: true)
            && !PersistedValues.Match(defaultNode, newNode, GetValueType(frame, name))
        )
        {
            AddValueChange(frame, name, defaultNode, newNode, valueKind);
        }
    }

    private void CompareValues(
        Frame frame,
        string name,
        JsonNode? oldNode,
        JsonNode? newNode,
        ProjectChangeKind valueKind
    )
    {
        if (
            oldNode is JsonObject oldObject
            && newNode is JsonObject newObject
            && IsObject(oldObject)
            && IsObject(newObject)
        )
        {
            CompareSlot(frame, name, oldObject, newObject, valueKind);
        }
        else if (oldNode is JsonArray oldArray && newNode is JsonArray newArray && IsIdentityArray(oldArray, newArray))
        {
            CompareChildren(frame, name, oldArray, newArray);
        }
        else if (
            frame.IsNodeMember
            && name == SetterKey
            && oldNode is JsonObject oldSetter
            && newNode is JsonObject newSetter
            && oldSetter[AnimationKey] is JsonObject
            && newSetter[AnimationKey] is JsonObject
        )
        {
            // Both sides animate the port: compare the animation inside the Setter wrapper (see ComparePortSetter);
            // with an animation on one side only, the change stays one item for the port below.
            ComparePortSetter(frame, oldSetter, newSetter);
        }
        else if (!PersistedValues.Match(oldNode, newNode, GetValueType(frame, name)))
        {
            AddValueChange(frame, name, oldNode, newNode, valueKind);
        }
    }

    // The objects in one member slot: another type replaces the object, the same type is compared member by member.
    private void CompareSlot(
        Frame frame,
        string name,
        JsonObject oldObject,
        JsonObject newObject,
        ProjectChangeKind valueKind
    )
    {
        Type? declaredType = PersistedMembers.ValueType(frame.OwnerType, name);
        PersistedType oldType = PersistedType.Of(oldObject, declaredType);
        PersistedType newType = PersistedType.Of(newObject, declaredType);
        string display = PersistedMembers.DisplayName(frame.OwnerType, name);
        if (!oldType.IsSameAs(newType))
        {
            (ProjectChangeValue oldValue, ProjectChangeValue newValue) = DescribeTypes(oldType, newType);
            Add(
                ProjectChangeKind.ObjectReplaced,
                Format(Strings.VersionChange_ReplacedFormat, display),
                frame,
                display,
                name,
                oldValue,
                newValue
            );
        }
        else if (PersistedJson.TryGetId(newObject, out Guid id) && PersistedJson.TryGetId(oldObject, out _))
        {
            CompareObject(frame.Enter(id, display, newType.Type), oldObject, newObject);
        }
        else if (!PersistedJson.Equal(oldObject, newObject))
        {
            AddValueChange(frame, name, oldObject, newObject, valueKind);
        }
    }

    private void CompareObject(Frame frame, JsonObject oldObject, JsonObject newObject)
    {
        if (IsGraph(frame.OwnerType))
        {
            CompareGraph(frame, oldObject, newObject);
            return;
        }

        bool isTimeAnchor = IsTimeAnchor(oldObject) || IsTimeAnchor(newObject);
        frame = frame with
        {
            OldAnchorStart = GetAnchorStart(oldObject, frame.OldAnchorStart),
            NewAnchorStart = GetAnchorStart(newObject, frame.NewAnchorStart),
        };
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldObject,
                newObject,
                frame.OwnerType
            )
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey || (frame.IsNodeMember && IsPortBookkeeping(name)))
            {
                continue;
            }

            // A time anchor's Start, Duration and ZIndex are copies of its element's, which the element's items report.
            if (isTimeAnchor && name is StartKey or DurationKey or ZIndexKey)
                continue;

            CompareMember(frame, name, oldObject, oldKey, newObject, newKey, ProjectChangeKind.PropertyChanged);
        }
    }

    // Children are matched by Id. A child whose place among the others changed is reported once, not each child it
    // passed: the children outside a longest run that kept its order are the ones that moved.
    private void CompareChildren(Frame frame, string name, JsonArray oldArray, JsonArray newArray)
    {
        var (oldItems, oldPositions) = IdentityItems.Of(oldArray);
        var (newItems, newPositions) = IdentityItems.Of(newArray);
        Type? itemType = PersistedMembers.ItemType(frame.OwnerType, name);

        foreach ((Guid id, JsonObject item) in oldItems)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddChild(
                    ProjectChangeKind.ObjectRemoved,
                    Strings.VersionChange_RemovedFormat,
                    frame,
                    name,
                    item,
                    itemType
                );
            }
        }

        foreach ((Guid id, JsonObject item) in newItems)
        {
            if (!oldPositions.ContainsKey(id))
            {
                AddChild(ProjectChangeKind.ObjectAdded, Strings.VersionChange_AddedFormat, frame, name, item, itemType);
            }
        }

        HashSet<Guid> moved = FindMoved(oldItems, newPositions);
        foreach ((Guid id, JsonObject item) in newItems)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                continue;
            }

            if (moved.Contains(id))
            {
                AddChild(
                    ProjectChangeKind.ObjectReordered,
                    Strings.VersionChange_ReorderedFormat,
                    frame,
                    name,
                    item,
                    itemType,
                    GetPosition(oldPosition),
                    GetPosition(newPositions[id])
                );
            }

            CompareChild(frame, name, oldItems[oldPosition].Item, item, id, itemType);
        }
    }

    private void CompareChild(Frame frame, string name, JsonObject oldItem, JsonObject newItem, Guid id, Type? itemType)
    {
        PersistedType oldType = PersistedType.Of(oldItem, itemType);
        PersistedType newType = PersistedType.Of(newItem, itemType);
        if (oldType.IsSameAs(newType))
        {
            CompareObject(
                frame.Enter(id, GetChildName(frame.OwnerType, newItem, newType), newType.Type),
                oldItem,
                newItem
            );
            return;
        }

        (ProjectChangeValue oldValue, ProjectChangeValue newValue) = DescribeTypes(oldType, newType);
        Add(
            ProjectChangeKind.ObjectReplaced,
            Format(Strings.VersionChange_ReplacedFormat, GetChildName(frame.OwnerType, oldItem, oldType)),
            frame,
            null,
            name,
            oldValue,
            newValue
        );
    }

    private void CompareAnimations(Frame frame, JsonObject? oldAnimations, JsonObject? newAnimations)
    {
        foreach (
            (string key, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldAnimations,
                newAnimations,
                frame.OwnerType
            )
        )
        {
            var oldAnimation = PersistedJson.Get(oldAnimations, oldKey) as JsonObject;
            var newAnimation = PersistedJson.Get(newAnimations, newKey) as JsonObject;
            string display = PersistedMembers.DisplayName(frame.OwnerType, key);
            if (
                oldAnimation is not null
                && newAnimation is not null
                && PersistedType.Of(oldAnimation, null).IsSameAs(PersistedType.Of(newAnimation, null))
            )
            {
                CompareAnimation(frame, key, display, oldAnimation, newAnimation);
                continue;
            }

            if (oldAnimation is not null)
            {
                Add(
                    ProjectChangeKind.AnimationRemoved,
                    Format(Strings.VersionChange_AnimationRemovedFormat, display),
                    frame,
                    display,
                    key,
                    time: GetFirstKeyFrameTime(oldAnimation, frame.OldAnchorStart)
                );
            }

            if (newAnimation is not null)
            {
                Add(
                    ProjectChangeKind.AnimationAdded,
                    Format(Strings.VersionChange_AnimationAddedFormat, display),
                    frame,
                    display,
                    key,
                    time: GetFirstKeyFrameTime(newAnimation, frame.NewAnchorStart)
                );
            }
        }
    }

    // Key frame items belong to the animated property: their object path ends at its owner and their property name
    // is the property's. Other members of the animation, such as UseGlobalClock, are the animation's own.
    private void CompareAnimation(
        Frame frame,
        string key,
        string display,
        JsonObject oldAnimation,
        JsonObject newAnimation
    )
    {
        Guid? id = PersistedJson.TryGetId(newAnimation, out Guid animationId) ? animationId : null;
        Frame animationFrame = frame.Enter(id, display, PersistedType.Of(newAnimation, null).Type);
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldAnimation,
                newAnimation,
                animationFrame.OwnerType
            )
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey)
            {
                continue;
            }

            if (
                name == KeyFramesKey
                && PersistedJson.Get(oldAnimation, oldKey) is JsonArray oldKeyFrames
                && PersistedJson.Get(newAnimation, newKey) is JsonArray newKeyFrames
            )
            {
                CompareKeyFrames(
                    frame,
                    key,
                    display,
                    oldKeyFrames,
                    newKeyFrames,
                    GetTimeOrigin(oldAnimation, frame.OldAnchorStart),
                    GetTimeOrigin(newAnimation, frame.NewAnchorStart)
                );
            }
            else
            {
                CompareMember(
                    animationFrame,
                    name,
                    oldAnimation,
                    oldKey,
                    newAnimation,
                    newKey,
                    ProjectChangeKind.PropertyChanged
                );
            }
        }
    }

    // A key frame list is kept in time order, so a key frame that moved past another is reported as moved, not
    // reordered. The items belong to the animated property: member is its display name when the owner frame does
    // not already end at it, as a port frame does.
    private void CompareKeyFrames(
        Frame frame,
        string key,
        string? member,
        JsonArray oldKeyFrames,
        JsonArray newKeyFrames,
        MediaTime oldOrigin,
        MediaTime newOrigin
    )
    {
        Type? propertyType = GetValueType(frame, key);
        var (oldItems, oldPositions) = IdentityItems.Of(oldKeyFrames);
        var (newItems, newPositions) = IdentityItems.Of(newKeyFrames);

        foreach ((Guid id, JsonObject keyFrame) in oldItems)
        {
            if (!newPositions.ContainsKey(id))
            {
                Add(
                    ProjectChangeKind.KeyFrameRemoved,
                    Strings.VersionChange_KeyFrameRemoved,
                    frame,
                    member,
                    key,
                    oldValue: ChangeValueFormatter.Format(
                        keyFrame[ValueKey],
                        GetKeyFrameValueType(keyFrame, propertyType)
                    ),
                    time: oldOrigin + GetKeyTime(keyFrame),
                    keyFrameId: id
                );
            }
        }

        foreach ((Guid id, JsonObject keyFrame) in newItems)
        {
            MediaTime time = newOrigin + GetKeyTime(keyFrame);
            Type? valueType = GetKeyFrameValueType(keyFrame, propertyType);
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                Add(
                    ProjectChangeKind.KeyFrameAdded,
                    Strings.VersionChange_KeyFrameAdded,
                    frame,
                    member,
                    key,
                    newValue: ChangeValueFormatter.Format(keyFrame[ValueKey], valueType),
                    time: time,
                    keyFrameId: id
                );
                continue;
            }

            JsonObject oldKeyFrame = oldItems[oldPosition].Item;
            if (!PersistedValues.TimesMatch(oldKeyFrame[KeyTimeKey], keyFrame[KeyTimeKey]))
            {
                Add(
                    ProjectChangeKind.KeyFrameMoved,
                    Strings.VersionChange_KeyFrameMoved,
                    frame,
                    member,
                    key,
                    ChangeValueFormatter.Time(oldOrigin + GetKeyTime(oldKeyFrame)),
                    ChangeValueFormatter.Time(time),
                    time,
                    id
                );
            }

            if (!PersistedValues.Match(oldKeyFrame[ValueKey], keyFrame[ValueKey], valueType))
            {
                (ProjectChangeValue oldValue, ProjectChangeValue newValue) = ChangeValueFormatter.FormatChange(
                    oldKeyFrame[ValueKey],
                    keyFrame[ValueKey],
                    valueType
                );
                Add(
                    ProjectChangeKind.KeyFrameValueChanged,
                    Strings.VersionChange_KeyFrameValueChanged,
                    frame,
                    member,
                    key,
                    oldValue,
                    newValue,
                    time,
                    id
                );
            }

            // An easing is saved as the name of its type, which a former name also gives.
            if (!PersistedJson.TypeNamesEqual(oldKeyFrame[EasingKey], keyFrame[EasingKey]))
            {
                (ProjectChangeValue oldValue, ProjectChangeValue newValue) = ChangeValueFormatter.FormatEasingChange(
                    oldKeyFrame[EasingKey],
                    keyFrame[EasingKey]
                );
                Add(
                    ProjectChangeKind.KeyFrameEasingChanged,
                    Strings.VersionChange_EasingChanged,
                    frame,
                    member,
                    key,
                    oldValue,
                    newValue,
                    time,
                    id
                );
            }
        }
    }

    private void CompareExpressions(Frame frame, JsonObject? oldExpressions, JsonObject? newExpressions)
    {
        foreach (
            (string key, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldExpressions,
                newExpressions,
                frame.OwnerType
            )
        )
        {
            JsonNode? oldExpression = WithoutPortExpression(PersistedJson.Get(oldExpressions, oldKey));
            JsonNode? newExpression = WithoutPortExpression(PersistedJson.Get(newExpressions, newKey));
            string display = PersistedMembers.DisplayName(frame.OwnerType, key);
            if (oldExpression is null && newExpression is not null)
            {
                Add(
                    ProjectChangeKind.ExpressionSet,
                    Strings.VersionChange_ExpressionSet,
                    frame,
                    display,
                    key,
                    newValue: GetExpressionText(newExpression)
                );
            }
            else if (oldExpression is not null && newExpression is null)
            {
                Add(
                    ProjectChangeKind.ExpressionRemoved,
                    Strings.VersionChange_ExpressionRemoved,
                    frame,
                    display,
                    key,
                    oldValue: GetExpressionText(oldExpression)
                );
            }
            else if (
                oldExpression is not null
                && newExpression is not null
                && !PersistedJson.Equal(oldExpression, newExpression)
            )
            {
                Add(
                    ProjectChangeKind.ExpressionChanged,
                    Strings.VersionChange_ExpressionChanged,
                    frame,
                    display,
                    key,
                    GetExpressionText(oldExpression),
                    GetExpressionText(newExpression)
                );
            }
        }
    }

    private void AddTiming(
        ProjectChangeKind kind,
        string title,
        string propertyName,
        ProjectChangeValue oldValue,
        ProjectChangeValue newValue,
        MediaTime time
    )
    {
        _items.Add(new ProjectChange(kind, title, null, oldValue, newValue, time, [], propertyName));
    }

    // A node's port or member changes as a whole: its path ends at it and its title names it.
    private void AddValueChange(Frame frame, string name, JsonNode? oldNode, JsonNode? newNode, ProjectChangeKind kind)
    {
        (ProjectChangeValue oldValue, ProjectChangeValue newValue) = ChangeValueFormatter.FormatChange(
            oldNode,
            newNode,
            GetValueType(frame, name)
        );
        if (frame.IsNodeMember && frame.Crumbs.Count > 0)
        {
            Add(
                kind,
                Format(Strings.VersionChange_ChangedFormat, frame.Crumbs[^1]),
                frame,
                null,
                name,
                oldValue,
                newValue
            );
            return;
        }

        string display = PersistedMembers.DisplayName(frame.OwnerType, name);
        Add(kind, Format(Strings.VersionChange_ChangedFormat, display), frame, display, name, oldValue, newValue);
    }

    // A child is named in the title; the path ends at the object that holds the list.
    private void AddChild(
        ProjectChangeKind kind,
        string format,
        Frame frame,
        string name,
        JsonObject item,
        Type? itemType,
        ProjectChangeValue? oldValue = null,
        ProjectChangeValue? newValue = null
    )
    {
        string title = Format(format, GetChildName(frame.OwnerType, item, PersistedType.Of(item, itemType)));
        Add(kind, title, frame, null, name, oldValue, newValue);
    }

    private void Add(
        ProjectChangeKind kind,
        string title,
        Frame frame,
        string? member,
        string propertyName,
        ProjectChangeValue? oldValue = null,
        ProjectChangeValue? newValue = null,
        MediaTime? time = null,
        Guid? keyFrameId = null
    )
    {
        _items.Add(
            new ProjectChange(
                kind,
                title,
                frame.GetPath(member),
                oldValue,
                newValue,
                time,
                frame.ObjectPath,
                propertyName,
                keyFrameId
            )
        );
    }

    internal static string Format(string format, string argument) =>
        string.Format(CultureInfo.CurrentCulture, format, argument);

    internal static string Format(string format, string first, string second) =>
        string.Format(CultureInfo.CurrentCulture, format, first, second);

    // The value type of a member: T of its property, or for a port's value, the port's T.
    private static Type? GetValueType(Frame frame, string name) =>
        PersistedMembers.ValueType(frame.OwnerType, name)
        ?? (frame.IsNodeMember && name == SetterKey ? GetNodeMemberValueType(frame.OwnerType) : null);

    // Two types that show alike, such as two plugins' types of one name, show the names they are saved under.
    private static (ProjectChangeValue Old, ProjectChangeValue New) DescribeTypes(
        PersistedType oldType,
        PersistedType newType
    )
    {
        string oldText = oldType.DisplayName;
        string newText = newType.DisplayName;
        if (oldText == newText)
        {
            oldText = oldType.Name ?? oldText;
            newText = newType.Name ?? newText;
        }

        return ChangeValueFormatter.TextPair(oldText, newText);
    }

    // An object, as opposed to a value saved as an object, has an Id or a $type.
    private static bool IsObject(JsonObject obj) =>
        obj.ContainsKey(PersistedJson.IdKey) || obj.ContainsKey(PersistedJson.TypeKey);

    // An array of objects that each have an Id of their own is a list of children.
    private static bool IsIdentityArray(JsonArray oldArray, JsonArray newArray) =>
        oldArray.Count + newArray.Count > 0 && HasUniqueIds(oldArray) && HasUniqueIds(newArray);

    private static bool HasUniqueIds(JsonArray array)
    {
        var ids = new HashSet<Guid>();
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject obj || !PersistedJson.TryGetId(obj, out Guid id) || !ids.Add(id))
            {
                return false;
            }
        }

        return true;
    }

    // The children common to both sides that are not on a longest run whose order the new side keeps.
    private static HashSet<Guid> FindMoved(
        List<(Guid Id, JsonObject Item)> oldItems,
        Dictionary<Guid, int> newPositions
    )
    {
        List<Guid> common = oldItems.Select(item => item.Id).Where(newPositions.ContainsKey).ToList();
        int[] positions = common.Select(id => newPositions[id]).ToArray();
        // Patience sorting: tails[k] is the last index of the run of length k + 1 that ends lowest.
        var tails = new List<int>();
        int[] previous = new int[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            int low = 0;
            int high = tails.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (positions[tails[middle]] < positions[i])
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            previous[i] = low > 0 ? tails[low - 1] : -1;
            if (low == tails.Count)
            {
                tails.Add(i);
            }
            else
            {
                tails[low] = i;
            }
        }

        var kept = new HashSet<Guid>();
        for (int i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = previous[i])
        {
            kept.Add(common[i]);
        }

        return common.Where(id => !kept.Contains(id)).ToHashSet();
    }

    private static ProjectChangeValue GetPosition(int index) =>
        ChangeValueFormatter.Text((index + 1).ToString(CultureInfo.CurrentCulture));

    // An object is shown by its name, or else by its type's.
    private static string GetObjectName(JsonObject obj, PersistedType type) =>
        PersistedJson.GetString(obj, NameKey) is { Length: > 0 } name ? name : type.DisplayName;

    // A node's ports are named as the node names the property they stand for.
    private static string GetChildName(Type? ownerType, JsonObject item, PersistedType type) =>
        IsNodeMember(type.Type) ? GetPortName(item, ownerType) : GetObjectName(item, type);

    // A time anchor persists the Start, Duration and ZIndex of its element (EngineObject.SerializeMembers).
    private static bool IsTimeAnchor(JsonObject obj) =>
        obj.ContainsKey(StartKey) && obj.ContainsKey(DurationKey) && obj.ContainsKey(ZIndexKey);

    // Key frame times count from the nearest time anchor. A transition is not one: it takes its element's range.
    private static MediaTime GetAnchorStart(JsonObject obj, MediaTime inherited) =>
        IsTimeAnchor(obj) && PersistedJson.ReadTime(obj[StartKey]) is { } start ? start : inherited;

    private static MediaTime GetTimeOrigin(JsonObject animation, MediaTime anchorStart) =>
        PersistedJson.GetBoolean(animation, UseGlobalClockKey) ? MediaTime.Zero : anchorStart;

    private static MediaTime GetKeyTime(JsonObject keyFrame) =>
        PersistedJson.ReadTime(keyFrame[KeyTimeKey]) ?? MediaTime.Zero;

    private static MediaTime? GetFirstKeyFrameTime(JsonObject animation, MediaTime anchorStart)
    {
        MediaTime? first = null;
        if (animation[KeyFramesKey] is JsonArray keyFrames)
        {
            foreach (JsonNode? node in keyFrames)
            {
                if (
                    node is JsonObject keyFrame
                    && PersistedJson.ReadTime(keyFrame[KeyTimeKey]) is { } keyTime
                    && (first is null || keyTime < first.Value)
                )
                {
                    first = keyTime;
                }
            }
        }

        return first is { } time ? GetTimeOrigin(animation, anchorStart) + time : null;
    }

    // T of the key frame's type, or else of the animated property.
    private static Type? GetKeyFrameValueType(JsonObject keyFrame, Type? propertyType) =>
        PersistedMembers.ValueType(PersistedType.Of(keyFrame, null).Type, ValueKey) ?? propertyType;

    private static ProjectChangeValue GetExpressionText(JsonNode expression) =>
        ChangeValueFormatter.Text(PersistedJson.ToText(expression));

    // Where a comparison is: the Ids and crumbs of the objects above, the type of the object whose members are
    // compared, and on each side the start of the time anchor that its key frame times count from.
    private sealed record Frame(
        IReadOnlyList<Guid> ObjectPath,
        IReadOnlyList<string> Crumbs,
        Type? OwnerType,
        MediaTime OldAnchorStart,
        MediaTime NewAnchorStart
    )
    {
        public bool IsNodeMember => ElementChangeClassifier.IsNodeMember(OwnerType);

        // An object without an Id adds no Id to the path.
        public Frame Enter(Guid? id, string crumb, Type? ownerType) =>
            this with
            {
                ObjectPath = id is { } value ? [.. ObjectPath, value] : ObjectPath,
                Crumbs = [.. Crumbs, crumb],
                OwnerType = ownerType,
            };

        public string? GetPath(string? member)
        {
            IEnumerable<string> crumbs = member is null ? Crumbs : Crumbs.Append(member);
            string path = string.Join(PathSeparator, crumbs);
            return path.Length == 0 ? null : path;
        }
    }
}
