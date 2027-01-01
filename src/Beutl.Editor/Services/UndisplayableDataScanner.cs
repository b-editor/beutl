using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

internal enum UndisplayableDataKind
{
    TypeNotFound,
    DeserializationFailed,
    UnmigratedLegacyContent,
    UnknownMembers,
    UnknownAnimations,
    UnknownExpressions,
    LossyEasing,
    DroppedValue,
}

internal sealed record UndisplayableDataEntry
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    public Scene? Scene { get; init; }
    public Element? Element { get; init; }
    public CoreObject? TargetObject { get; init; }
    public CoreObject? PropertyOwner { get; init; }
    public string? PropertyName { get; init; }
    public ElementEdge? TransitionEdge { get; init; }
    public GraphModel? RootGraph { get; init; }
    public GraphModel? ContainingGraph { get; init; }
    public GraphNode? GraphNode { get; init; }
    public IKeyFrameAnimation? Animation { get; init; }
    public KeyFrame? KeyFrame { get; init; }
    public TimelineLayer? Layer { get; init; }
    public SceneMarker? Marker { get; init; }
    // What the user calls the place: the element, and the setting of it where the element itself can be shown.
    public required string Title { get; init; }
    // The scene, the layer and the time of it.
    public required string Place { get; init; }
    // Every step to it in the saved data.
    public required string Breadcrumb { get; init; }
    public required UndisplayableDataKind Kind { get; init; }
    public string? TypeName { get; init; }
    public IReadOnlyList<string> UnknownKeys { get; init; } = [];
    public string? ErrorMessage { get; init; }
    public string? SourceFilePath { get; init; }
    public bool IsRecoveryProtected { get; init; }
    public bool IsUnreadableElement { get; init; }
    public bool IsLegacyNodeTree { get; init; }
    public JsonNode? Json { get; init; }
    public byte[]? OriginalFile { get; init; }

    // Why it cannot be shown.
    public MissingContent Cause
        => Kind switch
        {
            UndisplayableDataKind.TypeNotFound => MissingContent.OfType(TypeName),
            // What the type of the object does not know is from a later version of it.
            UndisplayableDataKind.UnknownMembers or UndisplayableDataKind.UnknownAnimations or UndisplayableDataKind.UnknownExpressions
                => MissingContent.OfAssembly(TargetObject?.GetType().Assembly.GetName().Name),
            UndisplayableDataKind.UnmigratedLegacyContent => new(MissingContentCause.Beutl1),
            UndisplayableDataKind.LossyEasing or UndisplayableDataKind.DroppedValue when TypeName is { } type && TypeFormat.ToType(type) is null
                => MissingContent.OfType(type),
            _ => new(MissingContentCause.Broken),
        };

    public bool HasPreview => Json is not null || OriginalFile is not null || Kind == UndisplayableDataKind.LossyEasing;

    public static string GetKindLabel(UndisplayableDataKind kind, bool unreadable = false, bool? legacyNodeTree = null)
        => kind switch
        {
            UndisplayableDataKind.TypeNotFound => UndisplayableDataStrings.TypeNotFound,
            UndisplayableDataKind.DeserializationFailed => unreadable
                ? UndisplayableDataStrings.UnreadableElement : UndisplayableDataStrings.DeserializationFailed,
            UndisplayableDataKind.UnmigratedLegacyContent => legacyNodeTree switch
            {
                true => UndisplayableDataStrings.LegacyNodeTree,
                false => UndisplayableDataStrings.LegacyOperator,
                null => UndisplayableDataStrings.LegacyContent,
            },
            UndisplayableDataKind.UnknownMembers => UndisplayableDataStrings.UnknownMembers,
            UndisplayableDataKind.UnknownAnimations => UndisplayableDataStrings.UnknownAnimations,
            UndisplayableDataKind.UnknownExpressions => UndisplayableDataStrings.UnknownExpressions,
            UndisplayableDataKind.LossyEasing => UndisplayableDataStrings.LossyEasing,
            _ => UndisplayableDataStrings.DroppedValue,
        };

    public string GetPreview()
    {
        if (OriginalFile is { } bytes)
        {
            string text = RecoveredElementJsonScanner.DecodeRecoveryMetadata(bytes);
            return RecoveredElementJsonScanner.TryParseTopLevelObject(text)?.ToJsonString(s_indented) ?? text;
        }

        return Json?.ToJsonString(s_indented) ?? "null";
    }
}

internal static class UndisplayableDataScanner
{
    public static IReadOnlyList<UndisplayableDataEntry> Scan(Project project, Scene? currentScene = null)
    {
        var entries = new List<UndisplayableDataEntry>();
        var scenes = project.Items.OfType<Scene>().ToArray();
        if (currentScene is not null && scenes.Contains(currentScene))
            ScanScene(currentScene, project, entries);

        foreach (Scene scene in scenes)
        {
            if (!ReferenceEquals(scene, currentScene))
                ScanScene(scene, project, entries);
        }

        foreach (ProjectItem item in project.Items)
        {
            if (item is not Scene)
                VisitObjectGraph(item, project, scene: null, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene: null)));
        }

        ReportDirectObjectIssues(project, project, scene: null, entries);
        return entries;
    }

    public static IReadOnlyList<UndisplayableDataEntry> Scan(Scene scene)
    {
        var entries = new List<UndisplayableDataEntry>();
        ScanScene(scene, scene.FindHierarchicalParent<Project>(), entries);
        return entries;
    }

    // The timeline only needs counts. It does not build breadcrumbs, detail rows or JSON previews.
    public static IReadOnlyDictionary<UndisplayableDataKind, int> CountIssues(Element element)
    {
        Dictionary<UndisplayableDataKind, int>? counts = null;
        VisitObjectGraph(element, project: null, element.FindHierarchicalParent<Scene>(), element, (_, issue) =>
        {
            counts ??= new();
            counts[issue.Kind] = counts.GetValueOrDefault(issue.Kind) + 1;
        });
        return counts is not null ? counts : System.Collections.ObjectModel.ReadOnlyDictionary<UndisplayableDataKind, int>.Empty;
    }

    private static void ScanScene(Scene scene, Project? project, List<UndisplayableDataEntry> entries)
    {
        ReportDirectObjectIssues(scene, project, scene, entries);
        foreach (TimelineLayer layer in scene.Layers)
            VisitObjectGraph(layer, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (SceneMarker marker in scene.Markers)
            VisitObjectGraph(marker, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (SceneInput input in scene.Inputs)
            VisitObjectGraph(input, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (Element element in scene.Children)
            VisitObjectGraph(element, project, scene, element, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));
    }

    private static void ReportDirectObjectIssues(CoreObject obj, Project? project, Scene? scene, List<UndisplayableDataEntry> entries)
    {
        var visit = new CoreSerializationVisit(obj, null, null, null, null);
        if (obj is IFallback fallback)
        {
            entries.Add(CreateEntry(visit, FallbackIssue(fallback), project, scene));
            return;
        }

        if (obj.UnknownMembers is { Count: > 0 } members)
            entries.Add(CreateEntry(visit, new(UndisplayableDataKind.UnknownMembers, Json: members), project, scene));
    }

    private static void VisitObjectGraph(
        CoreObject root,
        Project? project,
        Scene? scene,
        Element? element,
        Action<CoreSerializationVisit, Issue> report)
    {
        HashSet<object>? reported = null;
        Dictionary<CoreObject, CoreSerializationVisit>? recoveryLocations = element is { IsRecoveryProtected: true }
            ? new(ReferenceEqualityComparer.Instance)
            : null;
        CoreSerializer.Visit(root, visit =>
        {
            if (CrossedOwnershipBoundary(visit, root, scene, element))
                return CoreSerializationVisitAction.SkipChildren;

            if (recoveryLocations is not null && visit.Value is CoreObject core)
                recoveryLocations.TryAdd(core, visit);

            if (visit.Value is IFallback fallback)
            {
                if (FirstReport(fallback)) report(visit, FallbackIssue(fallback));
            }
            else if (visit.Value is CoreObject obj)
            {
                JsonObject? members = obj.UnknownMembers;
                JsonObject? animations = (obj as EngineObject)?.UnknownAnimations;
                JsonObject? expressions = (obj as EngineObject)?.UnknownExpressions;
                bool lossy = obj is KeyFrame { HasLossyEasing: true };
                if ((members is { Count: > 0 } || animations is { Count: > 0 } || expressions is { Count: > 0 } || lossy)
                    && FirstReport(obj))
                {
                    if (members is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownMembers, Json: members));
                    if (animations is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownAnimations, Json: animations));
                    if (expressions is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownExpressions, Json: expressions));
                    if (lossy) report(visit, EasingIssue((KeyFrame)obj));
                }
            }

            return CoreSerializationVisitAction.Continue;
        });

        if (element is { IsRecoveryProtected: true } && recoveryLocations is not null)
        {
            ReportRecovery(element, recoveryLocations, report);
        }

        bool FirstReport(object value) => (reported ??= new(ReferenceEqualityComparer.Instance)).Add(value);
    }

    // Reference properties (such as SceneDrawable.ReferencedScene or BrushPresenter.Target) serialize their
    // target object directly, so CoreSerializer.Visit would otherwise walk across ownership boundaries.
    // Prune foreign targets before they or their descendants are visited so each issue is reported only
    // under its real owner and bounce-back references never mark local descendants visited early.
    private static bool CrossedOwnershipBoundary(CoreSerializationVisit visit, CoreObject root, Scene? scene, Element? element)
    {
        if (ReferenceEquals(visit.Value, root))
            return false;

        if (visit.Value is Scene or Element or Project)
            return true;

        if (visit.Value is IHierarchical hierarchical)
        {
            if (element is not null
                && hierarchical.FindHierarchicalParent<Element>(includeSelf: true) is { } ownerElement
                && !ReferenceEquals(ownerElement, element))
            {
                return true;
            }

            if (scene is not null
                && hierarchical.FindHierarchicalParent<Scene>(includeSelf: true) is { } ownerScene
                && !ReferenceEquals(ownerScene, scene))
            {
                return true;
            }
        }

        return false;
    }

    private static void ReportRecovery(
        Element element,
        Dictionary<CoreObject, CoreSerializationVisit> locations,
        Action<CoreSerializationVisit, Issue> report)
    {
        if (element.SuppressedStorageSource is not { } source) return;

        var incidentsByOwner = (source.RecoveryIncidents ?? []).ToLookup(incident =>
            incident.Owner is { } reference && reference.TryGetTarget(out var owner) ? owner : null,
            ReferenceEqualityComparer.Instance);
        CoreSerializationVisit elementVisit = locations[element];
        HashSet<CoreObject>? saved = null;

        foreach (var (owner, member) in SceneRecovery.GetUnresolvedDroppedValues(element, IsInGraph))
        {
            CoreSerializationVisit visit = locations.GetValueOrDefault(owner, elementVisit);
            var matches = incidentsByOwner[owner]
                .Where(incident => incident.IsDroppedValue && (member is null || incident.Member == member))
                .ToArray();
            if (matches.Length == 0)
            {
                report(visit, new(UndisplayableDataKind.DroppedValue, Target: owner, Member: member));
            }

            foreach (var incident in matches)
            {
                report(visit, RecoveryIssue(incident, owner, member));
            }
        }

        // Some values are written through a custom converter, outside the visit. Check their identity
        // against the live serialization so a repaired keyframe or removed owner stops appearing.
        foreach (SuppressedRecoveryIncident incident in source.RecoveryIncidents ?? [])
        {
            if (incident.IsDroppedValue || incident.CoveredByFallback) continue;
            if (incident.Owner is null)
            {
                report(elementVisit, RecoveryIssue(incident));
            }
            else if (incident.Owner.TryGetTarget(out var owner) && !locations.ContainsKey(owner))
            {
                if (owner is KeyFrame { HasLossyEasing: true } keyFrame && IsInGraph(owner))
                    report(elementVisit, EasingIssue(keyFrame) with { Target = owner });
                else if (owner is IFallback fallback && IsInGraph(owner))
                    report(elementVisit, FallbackIssue(fallback) with { Target = owner });
            }
        }

        bool IsInGraph(CoreObject owner)
        {
            if (locations.ContainsKey(owner)) return true;
            if (saved is null)
            {
                using var capture = new SerializedObjectCapture();
                CoreSerializer.SerializeToJsonObject(element, new CoreSerializerOptions
                {
                    BaseUri = element.Uri,
                    Mode = CoreSerializationMode.Write | CoreSerializationMode.EmbedReferencedObjects,
                });
                saved = new HashSet<CoreObject>(capture.Objects, ReferenceEqualityComparer.Instance);
            }

            return saved.Contains(owner);
        }
    }

    private static Issue RecoveryIssue(SuppressedRecoveryIncident incident, CoreObject? owner = null, string? member = null)
    {
        return new(UndisplayableDataKind.DroppedValue, incident.TypeName, incident.Message, incident.Json,
            Target: owner, Member: member);
    }

    private static Issue FallbackIssue(IFallback fallback)
    {
        if (fallback is FallbackEngineObject engine && SceneRecovery.GetUnreadableElementData(engine) is { } unreadable)
            return new(UndisplayableDataKind.DeserializationFailed, unreadable.TypeName, unreadable.ErrorMessage,
                IsUnreadable: true);

        fallback.TryGetTypeName(out string? typeName);
        if (fallback is FallbackEngineObject legacy && ElementMigration.IsUnmigratedContent(legacy))
        {
            JsonObject? original = ElementMigration.GetUnmigratedOperatorJson(legacy);
            if (original?["$type"] is JsonValue serializedType && serializedType.TryGetValue(out string? operatorType))
                typeName = operatorType;

            return new(UndisplayableDataKind.UnmigratedLegacyContent, typeName, fallback.ErrorMessage,
                original ?? fallback.Json, IsLegacyNodeTree: ElementMigration.IsUnmigratedNodeTree(legacy));
        }

        var kind = fallback.Reason == FallbackReason.TypeNotFound
            ? UndisplayableDataKind.TypeNotFound
            : UndisplayableDataKind.DeserializationFailed;
        return new(kind, typeName, fallback.ErrorMessage, fallback.Json);
    }

    private static Issue EasingIssue(KeyFrame keyFrame)
    {
        var failure = keyFrame.LossyEasingFailure;
        return new(UndisplayableDataKind.LossyEasing, failure?.TypeName, failure?.Message, keyFrame.LossyEasingJson);
    }

    private static UndisplayableDataEntry CreateEntry(CoreSerializationVisit visit, Issue issue, Project? project, Scene? scene)
    {
        var element = FindAncestor<Element>(visit);
        scene ??= FindAncestor<Scene>(visit);
        var layer = FindAncestor<TimelineLayer>(visit)
            ?? (element is null ? null : scene?.Layers.FirstOrDefault(item => item.ZIndex.Value == element.ZIndex.Value));
        var marker = FindAncestor<SceneMarker>(visit);
        var target = issue.Target ?? FindAncestor<CoreObject>(visit);
        var keyFrame = target as KeyFrame ?? FindAncestor<KeyFrame>(visit);
        var graphNode = visit.Value is GraphModel ? null : FindAncestor<GraphNode>(visit);
        GraphModel? containingGraph = null;
        GraphModel? rootGraph = null;
        ElementEdge? edge = null;
        CoreObject? propertyOwner = null;
        string? propertyName = issue.Member;
        IKeyFrameAnimation? animation = null;
        Uri? uri = target?.Uri;
        for (CoreSerializationVisit? item = visit; item is not null; item = item.Parent)
        {
            if (item.Value is GraphModel graph)
            {
                containingGraph ??= graph;
                rootGraph = graph;
            }

            uri ??= (item.Value as CoreObject)?.Uri;
            if (item.Value is IKeyFrameAnimation keyAnimation && animation is null)
            {
                animation = keyAnimation;
                if (item.Parent is { MemberName: "Animations", Parent.Value: EngineObject animationOwner })
                {
                    propertyOwner = animationOwner;
                    propertyName = item.DictionaryKey;
                }
                else if (FindAncestor<NodeMember>(item) is { } port)
                {
                    propertyOwner = port;
                    propertyName = port.Name.Value;
                }
            }
            else if (item.MemberName is { } member && item.Parent?.Value is CoreObject owner)
            {
                if (owner is Element)
                {
                    edge = member switch
                    {
                        nameof(Element.EnterTransition) => ElementEdge.Start,
                        nameof(Element.ExitTransition) => ElementEdge.End,
                        _ => edge,
                    };
                }
                else if (propertyOwner is null && issue.Member is null && visit.Value is IFallback)
                {
                    propertyOwner = owner;
                    propertyName = owner is NodeMember ? owner.Name.Value : member;
                }
            }
        }

        uri ??= element?.SuppressedStorageSource?.SourceUri ?? scene?.Uri ?? project?.Uri;
        bool unknown = issue.Kind is UndisplayableDataKind.UnknownMembers
            or UndisplayableDataKind.UnknownAnimations or UndisplayableDataKind.UnknownExpressions;
        string[] keys = unknown && issue.Json is JsonObject json ? [.. json.Select(member => member.Key)] : [];
        propertyName ??= keys.Length == 1 ? keys[0] : null;
        return new UndisplayableDataEntry
        {
            Scene = scene,
            Element = element,
            TargetObject = target,
            PropertyOwner = propertyOwner,
            PropertyName = propertyName,
            TransitionEdge = edge,
            RootGraph = rootGraph,
            ContainingGraph = containingGraph,
            GraphNode = graphNode,
            Animation = animation,
            KeyFrame = keyFrame,
            Layer = layer,
            Marker = marker,
            Title = MakeTitle(project, scene, element, layer, marker, target, propertyOwner, propertyName),
            Place = MakePlace(scene, element, layer, marker),
            Breadcrumb = MakeBreadcrumb(visit, project, scene, element, layer, marker, target, keyFrame, issue.Member),
            Kind = issue.Kind,
            TypeName = issue.TypeName,
            UnknownKeys = keys,
            ErrorMessage = issue.ErrorMessage,
            SourceFilePath = uri is { IsAbsoluteUri: true, IsFile: true } file ? file.LocalPath : null,
            IsRecoveryProtected = element?.IsRecoveryProtected == true,
            IsUnreadableElement = issue.IsUnreadable,
            IsLegacyNodeTree = issue.IsLegacyNodeTree,
            Json = issue.Json,
            OriginalFile = issue.IsUnreadable ? element?.SuppressedStorageSource?.RawBytes : null,
        };
    }

    private static string MakeTitle(
        Project? project, Scene? scene, Element? element, TimelineLayer? layer, SceneMarker? marker, CoreObject? target,
        CoreObject? propertyOwner, string? propertyName)
    {
        string owner = element is not null ? (string.IsNullOrWhiteSpace(element.Name.Value) ? NameOfContent(element) : element.Name.Value)
            : marker is not null ? Name(marker, UndisplayableDataStrings.Marker)
            : layer is not null ? LayerName(layer, layer.ZIndex.Value)
            : scene is not null ? Name(scene, Strings.Scene)
            : project is null ? UndisplayableDataStrings.WholeProject : Name(project, UndisplayableDataStrings.WholeProject);
        string? part = target switch
        {
            _ when propertyOwner is null or Element && (target == element || IsContent(target)) => null,
            FilterEffect or AudioEffect => GraphicsStrings.Effects,
            _ when propertyOwner is NodeMember => propertyName,
            _ when (propertyOwner as EngineObject)?.Properties.FirstOrDefault(property => property.Name == propertyName) is { } property
                => Property.GetLocalizedName(property),
            EngineObject content and not IFallback when !IsContent(content) => TypeDisplayHelpers.GetLocalizedName(content.GetType()),
            _ => null,
        };
        return part is null || part == owner ? owner : $"{owner} › {part}";

        bool IsContent(CoreObject? item) => item is EngineObject content && element?.Objects.Contains(content) == true;
    }

    // An element without a name goes by what it shows.
    private static string NameOfContent(Element element)
        => element.Objects.FirstOrDefault(content => content is not PortalObject) is { } shown
            ? TypeDisplayHelpers.GetLocalizedName(shown.GetType())
            : Strings.Element;

    private static string MakePlace(Scene? scene, Element? element, TimelineLayer? layer, SceneMarker? marker)
    {
        List<string> parts = [];
        if (scene is not null) parts.Add(Name(scene, Strings.Scene));
        if (element is not null)
        {
            parts.Add(LayerName(layer, element.ZIndex.Value));
            parts.Add(string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.TimeSpan, FormatTime(element.Range.Start), FormatTime(element.Range.End)));
        }
        else if (marker is not null)
        {
            parts.Add(FormatTime(marker.Time.Value));
        }

        return string.Join(" · ", parts);
    }

    private static string MakeBreadcrumb(
        CoreSerializationVisit visit, Project? project, Scene? scene, Element? element, TimelineLayer? layer,
        SceneMarker? marker, CoreObject? target, KeyFrame? keyFrame, string? member)
    {
        var parts = new List<string>
        {
            scene is null ? (project is null ? UndisplayableDataStrings.WholeProject : Name(project, UndisplayableDataStrings.WholeProject))
                : Name(scene, Strings.Scene),
        };
        if (element is not null)
        {
            int index = element.ZIndex.Value;
            parts.Add(string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.ClipLocation,
                Name(element, Strings.Element), LayerName(layer, index), FormatTime(element.Range.Start), FormatTime(element.Range.End)));
        }
        else if (layer is not null)
        {
            parts.Add(LayerName(layer, layer.ZIndex.Value));
        }
        else if (marker is not null)
        {
            parts.Add(string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.MarkerLocation,
                Name(marker, UndisplayableDataStrings.Marker), FormatTime(marker.Time.Value)));
        }

        var path = new Stack<string>();
        for (CoreSerializationVisit? item = visit; item is not null; item = item.Parent)
        {
            if (item.Value is Element or Scene or Project or TimelineLayer or SceneMarker) break;
            string? segment = item.Index is { } index ? $"[{index + 1}]" : item.MemberName ?? item.DictionaryKey;
            if (item.Value is CoreObject obj && item.Value is not KeyFrame)
            {
                string name = Name(obj, obj is IFallback ? Strings.Unknown : TypeDisplayHelpers.GetLocalizedName(obj.GetType()));
                segment = segment is null ? name : $"{segment} ({name})";
            }

            if (segment is not null) path.Push(segment);
        }
        parts.AddRange(path);
        if (visit.Value is Element && target is not null && target != element)
            parts.Add(Name(target, TypeDisplayHelpers.GetLocalizedName(target.GetType())));
        if (keyFrame is not null)
            parts.Add(string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.KeyframeLocation, FormatTime(keyFrame.KeyTime.Value)));
        if (member is not null) parts.Add(member);
        return string.Join(" › ", parts);
    }

    private static string Name(CoreObject obj, string fallback)
        => !string.IsNullOrWhiteSpace(obj.Name.Value) ? obj.Name.Value
            : obj.Uri is { IsAbsoluteUri: true, IsFile: true } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : fallback;

    private static string LayerName(TimelineLayer? layer, int index)
        => !string.IsNullOrWhiteSpace(layer?.Name.Value) ? layer.Name.Value
            : string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.LayerLocation, index);

    private static string FormatTime(MediaTime time) => time.ToTimeSpan().ToString("c", CultureInfo.CurrentCulture);

    private static T? FindAncestor<T>(CoreSerializationVisit visit) where T : class
    {
        for (CoreSerializationVisit? item = visit; item is not null; item = item.Parent)
            if (item.Value is T result) return result;
        return null;
    }

    private readonly record struct Issue(
        UndisplayableDataKind Kind,
        string? TypeName = null,
        string? ErrorMessage = null,
        JsonNode? Json = null,
        bool IsUnreadable = false,
        bool IsLegacyNodeTree = false,
        CoreObject? Target = null,
        string? Member = null);
}
