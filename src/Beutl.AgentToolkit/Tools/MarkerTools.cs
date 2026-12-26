using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record MarkerPoint(double X, double Y);

public sealed record MarkerEntry(
    string Id,
    string Scope,
    double TimeSeconds,
    string Name,
    string Note,
    string Color,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ElementTimeSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MarkerPoint? Position = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ElementId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ElementName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PropertyName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? TargetResolved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OutOfElementRange = null
);

public sealed record ListMarkersResponse(IReadOnlyList<MarkerEntry> Markers)
{
    // Marker timeSeconds are timeline seconds; subtract this for scene-relative times used by links and render_still.
    public double SceneStartSeconds { get; init; }
}

public sealed record AddMarkerResponse(MarkerEntry Marker);

public sealed record EditMarkerResponse(bool Changed, MarkerEntry Marker);

public sealed record RemoveMarkerResponse(
    string MarkerId,
    string Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ElementId = null
);

[McpServerToolType]
public sealed class MarkerTools(AgentSessionManager sessions) : ToolBase
{
    private const string ScopeScene = "scene";
    private const string ScopeFrame = "frame";
    private const string ScopeElement = "element";
    private const string ScopeProperty = "property";

    [McpServerTool(Name = "list_markers", ReadOnly = true)]
    [Description(
        "Lists markers across the scene: scene timeline markers (scope='scene'), frame-pinned markers (scope='frame'), element markers (scope='element'), and property markers (scope='property'). timeSeconds are timeline seconds; sceneStartSeconds is the scene's start in the same timeline seconds. For element/property markers, elementTimeSeconds is relative to Element.Start, and targetResolved reports whether a property marker's target still exists."
    )]
    public ToolResult<ListMarkersResponse> ListMarkers(
        [Description(
            "Optional scope filter: any of 'scene', 'frame', 'element', 'property'. Omit to list all markers."
        )]
            string[]? scopes = null,
        [Description("Optional element ID to list only markers on that element and its properties.")]
            string? elementId = null,
        [Description("Optional object ID to list only property markers targeting that object.")]
            string? objectId = null,
        [Description("Optional PascalCase property name to list only property markers on that property.")]
            string? propertyName = null,
        [Description("Optional inclusive start of a timeline time range in seconds.")] double? startSeconds = null,
        [Description("Optional inclusive end of a timeline time range in seconds.")] double? endSeconds = null
    ) =>
        Execute(() =>
        {
            HashSet<string>? scopeFilter = ParseScopeFilter(scopes);
            Guid? elementFilter = ParseOptionalId(elementId, nameof(elementId));
            Guid? objectFilter = ParseOptionalId(objectId, nameof(objectId));
            string? propertyFilter = string.IsNullOrEmpty(propertyName) ? null : propertyName;
            ValidateTimeWindow(startSeconds, endSeconds);

            IEditingSession session = sessions.RequireSession();
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                var results = new List<(double Time, int ScopeRank, MarkerEntry Entry)>();

                bool includeScene =
                    elementFilter is null
                    && objectFilter is null
                    && propertyFilter is null
                    && (scopeFilter is null || scopeFilter.Contains(ScopeScene) || scopeFilter.Contains(ScopeFrame));
                if (includeScene)
                {
                    foreach (SceneMarker marker in scene.Markers)
                    {
                        string scope = marker.Position.Value.HasValue ? ScopeFrame : ScopeScene;
                        double timelineSeconds = marker.Time.Value.ToSeconds();
                        if (!MatchesFilters(scope, timelineSeconds, scopeFilter, startSeconds, endSeconds))
                        {
                            continue;
                        }

                        MarkerEntry entry = CreateSceneMarkerEntry(marker);
                        results.Add((timelineSeconds, ScopeOrder(scope), entry));
                    }
                }

                bool includeElements =
                    scopeFilter is null || scopeFilter.Contains(ScopeElement) || scopeFilter.Contains(ScopeProperty);
                if (includeElements)
                {
                    bool hasPropertyFilter = objectFilter is not null || propertyFilter is not null;
                    IEnumerable<Element> elements = elementFilter is { } targetElementId
                        ? scene.Children.Where(element => element.Id.Value == targetElementId)
                        : scene.Children;

                    foreach (Element element in elements)
                    {
                        if (element.Markers.Count == 0)
                        {
                            continue;
                        }

                        foreach (ElementMarker marker in element.Markers)
                        {
                            if (hasPropertyFilter && !marker.TargetsProperty)
                            {
                                continue;
                            }

                            if (objectFilter is { } targetObjectId && marker.ObjectId.Value != targetObjectId)
                            {
                                continue;
                            }

                            if (
                                propertyFilter is not null
                                && !string.Equals(marker.PropertyName.Value, propertyFilter, StringComparison.Ordinal)
                            )
                            {
                                continue;
                            }

                            string scope = marker.TargetsProperty ? ScopeProperty : ScopeElement;
                            double timelineSeconds = (element.Start.Value + marker.Time.Value).ToSeconds();
                            if (!MatchesFilters(scope, timelineSeconds, scopeFilter, startSeconds, endSeconds))
                            {
                                continue;
                            }

                            MarkerEntry entry = CreateElementMarkerEntry(element, marker);
                            results.Add((timelineSeconds, ScopeOrder(scope), entry));
                        }
                    }
                }

                MarkerEntry[] ordered = results
                    .OrderBy(item => item.Time)
                    .ThenBy(item => item.ScopeRank)
                    .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
                    .Select(item => item.Entry)
                    .ToArray();

                return new ListMarkersResponse(ordered) { SceneStartSeconds = scene.Start.Value.ToSeconds() };
            });
        });

    [McpServerTool(Name = "add_marker")]
    [Description(
        "Adds a marker in one undo step: a scene timeline marker (timeSeconds), a frame-pinned marker (timeSeconds + position in scene pixels), an element marker (elementId + timeSeconds or elementTimeSeconds), or a property marker (objectId + propertyName, optionally with elementId). Element and property markers honor clip and layer locks. In a file session, follow with save_project."
    )]
    public ValueTask<ToolResult<AddMarkerResponse>> AddMarker(
        [Description(
            "Timeline time in seconds from timeline zero, rounded to the scene's frame rate. Required for scene/frame markers; for element/property markers, supply either timeSeconds or elementTimeSeconds."
        )]
            double? timeSeconds = null,
        [Description(
            "Element-local time in seconds from Element.Start, rounded to the scene's frame rate. Valid only for element/property markers; mutually exclusive with timeSeconds."
        )]
            double? elementTimeSeconds = null,
        [Description("Optional marker name. Omit for the default numbered name ('Marker N').")] string? name = null,
        [Description("Optional note text left on the marker.")] string? note = null,
        [Description(
            "Optional marker color (hex such as '#FFCC00' or '#FFFFCC00', or a named color such as 'Yellow', 'Red', 'CornflowerBlue'). Defaults to 'Yellow'."
        )]
            string? color = null,
        [Description(
            "Optional frame point in scene pixels ({x, y}) to pin a scene marker to the preview frame. Mutually exclusive with elementId, objectId, and propertyName."
        )]
            MarkerPoint? position = null,
        [Description(
            "Optional element ID from read_document_summary to attach the marker to an element. Required for element markers; optional for property markers when objectId uniquely identifies an element."
        )]
            string? elementId = null,
        [Description(
            "Optional object ID inside the element to attach the marker to a property. Must be paired with propertyName."
        )]
            string? objectId = null,
        [Description("Optional PascalCase property name on objectId. Must be paired with objectId.")]
            string? propertyName = null,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            if (timeSeconds.HasValue && elementTimeSeconds.HasValue)
            {
                throw ReconcileException.Rejected(
                    "Supply either timeSeconds or elementTimeSeconds, not both.",
                    nameof(timeSeconds)
                );
            }

            bool hasObjectId = !string.IsNullOrWhiteSpace(objectId);
            bool hasPropertyName = !string.IsNullOrWhiteSpace(propertyName);
            if (hasObjectId != hasPropertyName)
            {
                throw ReconcileException.Rejected(
                    "Supply both objectId and propertyName to attach a marker to a property.",
                    hasObjectId ? nameof(propertyName) : nameof(objectId)
                );
            }

            bool isElementTarget = !string.IsNullOrWhiteSpace(elementId) || hasObjectId;
            if (isElementTarget && position is not null)
            {
                throw ReconcileException.Rejected(
                    "position is only supported for scene frame markers and cannot be combined with elementId, objectId, or propertyName.",
                    nameof(position)
                );
            }

            if (!isElementTarget && elementTimeSeconds.HasValue)
            {
                throw ReconcileException.Rejected(
                    "elementTimeSeconds requires elementId (or objectId + propertyName).",
                    nameof(elementTimeSeconds)
                );
            }

            if (!timeSeconds.HasValue && !elementTimeSeconds.HasValue)
            {
                throw ReconcileException.Rejected(
                    isElementTarget ? "Supply timeSeconds or elementTimeSeconds." : "Supply timeSeconds.",
                    nameof(timeSeconds)
                );
            }

            Guid? parsedElementId = ParseOptionalId(elementId, nameof(elementId));
            Guid? parsedObjectId = ParseOptionalId(objectId, nameof(objectId));
            Color parsedColor = color is null ? Colors.Yellow : ParseColor(color, nameof(color));

            IEditingSession session = sessions.RequireSession();
            return await MutateSceneAsync(
                    session,
                    (scene, history) =>
                    {
                        if (!isElementTarget)
                        {
                            MediaTime time = ReadFrameTime(scene, timeSeconds!.Value, nameof(timeSeconds));
                            Point? pin = position is null
                                ? null
                                : ValidateFramePosition(scene, position, nameof(position));
                            string markerName = name ?? DefaultName(scene.Markers.Count);
                            var marker = new SceneMarker(time, markerName, parsedColor, note ?? string.Empty);
                            if (pin.HasValue)
                            {
                                marker.Position.Value = pin;
                            }

                            history.ExecuteInTransaction(
                                () => scene.Markers.Add(marker),
                                CommandNames.AddMarker,
                                cancellationToken: cancellationToken
                            );
                            return (true, new AddMarkerResponse(CreateSceneMarkerEntry(marker)));
                        }
                        else
                        {
                            (Element element, IProperty? targetProperty) = ResolveElementAndPropertyTarget(
                                scene,
                                parsedElementId,
                                parsedObjectId,
                                propertyName
                            );
                            if (scene.IsElementLocked(element))
                                throw LockedEdit(scene, element);

                            MediaTime elementTime = ResolveElementMarkerTime(
                                scene,
                                element,
                                timeSeconds,
                                elementTimeSeconds
                            );
                            string markerName = name ?? DefaultName(element.Markers.Count);
                            var marker = new ElementMarker(elementTime, markerName, parsedColor, note ?? string.Empty);
                            if (targetProperty is not null)
                            {
                                marker.SetTarget(targetProperty);
                            }

                            history.ExecuteInTransaction(
                                () => element.Markers.Add(marker),
                                CommandNames.AddMarker,
                                cancellationToken: cancellationToken
                            );
                            return (true, new AddMarkerResponse(CreateElementMarkerEntry(element, marker)));
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        });

    [McpServerTool(Name = "edit_marker")]
    [Description(
        "Updates an existing scene, frame, element, or property marker by markerId in one undo step. Only supplied fields change. Use clearPosition=true to unpin a frame marker, or clearPropertyTarget=true to turn a property marker into an element marker. Honors clip and layer locks. In a file session, follow with save_project."
    )]
    public ValueTask<ToolResult<EditMarkerResponse>> EditMarker(
        [Description("Marker ID from list_markers, add_marker, or read_document.")] string markerId,
        [Description(
            "Optional new timeline time in seconds from timeline zero, rounded to the scene's frame rate. Mutually exclusive with elementTimeSeconds."
        )]
            double? timeSeconds = null,
        [Description(
            "Optional new element-local time in seconds from Element.Start, rounded to the scene's frame rate. Valid only for element/property markers; mutually exclusive with timeSeconds."
        )]
            double? elementTimeSeconds = null,
        [Description("Optional new marker name.")] string? name = null,
        [Description("Optional new note text.")] string? note = null,
        [Description("Optional new color (hex or named Beutl color).")] string? color = null,
        [Description(
            "Optional new frame position ({x, y} in scene pixels) for a scene marker. Mutually exclusive with clearPosition."
        )]
            MarkerPoint? position = null,
        [Description(
            "When true on a scene marker, clears Position so it becomes a timeline-only marker. Mutually exclusive with position."
        )]
            bool clearPosition = false,
        [Description(
            "Optional new object ID inside the same element for an element marker. Must be paired with propertyName and is mutually exclusive with clearPropertyTarget."
        )]
            string? objectId = null,
        [Description(
            "Optional new PascalCase property name on objectId. Must be paired with objectId and is mutually exclusive with clearPropertyTarget."
        )]
            string? propertyName = null,
        [Description(
            "When true on an element marker, clears ObjectId and PropertyName so it becomes an element-level marker."
        )]
            bool clearPropertyTarget = false,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            Guid id = ParseRequiredId(markerId, nameof(markerId));
            if (timeSeconds.HasValue && elementTimeSeconds.HasValue)
            {
                throw ReconcileException.Rejected(
                    "Supply either timeSeconds or elementTimeSeconds, not both.",
                    nameof(timeSeconds)
                );
            }

            if (position is not null && clearPosition)
            {
                throw ReconcileException.Rejected(
                    "Supply either position or clearPosition=true, not both.",
                    nameof(position)
                );
            }

            bool hasObjectId = !string.IsNullOrWhiteSpace(objectId);
            bool hasPropertyName = !string.IsNullOrWhiteSpace(propertyName);
            if (hasObjectId != hasPropertyName)
            {
                throw ReconcileException.Rejected(
                    "Supply both objectId and propertyName to target a property.",
                    hasObjectId ? nameof(propertyName) : nameof(objectId)
                );
            }

            if (clearPropertyTarget && hasObjectId)
            {
                throw ReconcileException.Rejected(
                    "Supply either objectId/propertyName or clearPropertyTarget=true, not both.",
                    nameof(clearPropertyTarget)
                );
            }

            Guid? parsedObjectId = ParseOptionalId(objectId, nameof(objectId));
            Color? parsedColor = color is null ? null : ParseColor(color, nameof(color));

            IEditingSession session = sessions.RequireSession();
            return await MutateSceneAsync(
                    session,
                    (scene, history) =>
                    {
                        (Marker marker, Element? owner) = FindMarker(scene, id);

                        if (marker is SceneMarker sceneMarker)
                        {
                            if (elementTimeSeconds.HasValue)
                            {
                                throw ReconcileException.Rejected(
                                    "elementTimeSeconds is only valid for element and property markers.",
                                    nameof(elementTimeSeconds)
                                );
                            }

                            if (hasObjectId || clearPropertyTarget)
                            {
                                throw ReconcileException.Rejected(
                                    "objectId, propertyName, and clearPropertyTarget are only valid for element markers.",
                                    nameof(objectId)
                                );
                            }

                            MediaTime nextTime = timeSeconds.HasValue
                                ? ReadFrameTime(scene, timeSeconds.Value, nameof(timeSeconds))
                                : sceneMarker.Time.Value;
                            string nextName = name ?? sceneMarker.Name.Value;
                            string nextNote = note ?? sceneMarker.Note.Value;
                            Color nextColor = parsedColor ?? sceneMarker.Color.Value;
                            Point? nextPosition =
                                clearPosition ? null
                                : position is not null ? ValidateFramePosition(scene, position, nameof(position))
                                : sceneMarker.Position.Value;

                            bool changed =
                                nextTime != sceneMarker.Time.Value
                                || !string.Equals(nextName, sceneMarker.Name.Value, StringComparison.Ordinal)
                                || !string.Equals(nextNote, sceneMarker.Note.Value, StringComparison.Ordinal)
                                || nextColor != sceneMarker.Color.Value
                                || nextPosition != sceneMarker.Position.Value;
                            if (!changed)
                            {
                                return (false, new EditMarkerResponse(false, CreateSceneMarkerEntry(sceneMarker)));
                            }

                            history.ExecuteInTransaction(
                                () =>
                                {
                                    if (nextTime != sceneMarker.Time.Value)
                                        sceneMarker.Time.Value = nextTime;
                                    if (!string.Equals(nextName, sceneMarker.Name.Value, StringComparison.Ordinal))
                                        sceneMarker.Name.Value = nextName;
                                    if (!string.Equals(nextNote, sceneMarker.Note.Value, StringComparison.Ordinal))
                                        sceneMarker.Note.Value = nextNote;
                                    if (nextColor != sceneMarker.Color.Value)
                                        sceneMarker.Color.Value = nextColor;
                                    if (nextPosition != sceneMarker.Position.Value)
                                        sceneMarker.Position.Value = nextPosition;
                                },
                                CommandNames.EditMarker,
                                cancellationToken: cancellationToken
                            );

                            return (true, new EditMarkerResponse(true, CreateSceneMarkerEntry(sceneMarker)));
                        }
                        else
                        {
                            var elementMarker = (ElementMarker)marker;
                            Element element = owner!;
                            if (position is not null || clearPosition)
                            {
                                throw ReconcileException.Rejected(
                                    "position and clearPosition are only valid for scene markers.",
                                    nameof(position)
                                );
                            }

                            if (scene.IsElementLocked(element))
                                throw LockedEdit(scene, element);

                            MediaTime nextTime =
                                timeSeconds.HasValue || elementTimeSeconds.HasValue
                                    ? ResolveElementMarkerTime(scene, element, timeSeconds, elementTimeSeconds)
                                    : elementMarker.Time.Value;
                            string nextName = name ?? elementMarker.Name.Value;
                            string nextNote = note ?? elementMarker.Note.Value;
                            Color nextColor = parsedColor ?? elementMarker.Color.Value;

                            Guid? nextObjectId = elementMarker.ObjectId.Value;
                            string? nextPropertyName = elementMarker.PropertyName.Value;
                            if (clearPropertyTarget)
                            {
                                nextObjectId = null;
                                nextPropertyName = null;
                            }
                            else if (parsedObjectId.HasValue)
                            {
                                IProperty property = ResolvePropertyOnElement(
                                    element,
                                    parsedObjectId.Value,
                                    propertyName!
                                );
                                nextObjectId = ((CoreObject)property.GetOwnerObject()!).Id.Value;
                                nextPropertyName = property.Name;
                            }

                            bool changed =
                                nextTime != elementMarker.Time.Value
                                || !string.Equals(nextName, elementMarker.Name.Value, StringComparison.Ordinal)
                                || !string.Equals(nextNote, elementMarker.Note.Value, StringComparison.Ordinal)
                                || nextColor != elementMarker.Color.Value
                                || nextObjectId != elementMarker.ObjectId.Value
                                || !string.Equals(
                                    nextPropertyName,
                                    elementMarker.PropertyName.Value,
                                    StringComparison.Ordinal
                                );
                            if (!changed)
                            {
                                return (
                                    false,
                                    new EditMarkerResponse(false, CreateElementMarkerEntry(element, elementMarker))
                                );
                            }

                            history.ExecuteInTransaction(
                                () =>
                                {
                                    if (nextTime != elementMarker.Time.Value)
                                        elementMarker.Time.Value = nextTime;
                                    if (!string.Equals(nextName, elementMarker.Name.Value, StringComparison.Ordinal))
                                        elementMarker.Name.Value = nextName;
                                    if (!string.Equals(nextNote, elementMarker.Note.Value, StringComparison.Ordinal))
                                        elementMarker.Note.Value = nextNote;
                                    if (nextColor != elementMarker.Color.Value)
                                        elementMarker.Color.Value = nextColor;
                                    if (nextObjectId != elementMarker.ObjectId.Value)
                                        elementMarker.ObjectId.Value = nextObjectId;
                                    if (
                                        !string.Equals(
                                            nextPropertyName,
                                            elementMarker.PropertyName.Value,
                                            StringComparison.Ordinal
                                        )
                                    )
                                        elementMarker.PropertyName.Value = nextPropertyName;
                                },
                                CommandNames.EditMarker,
                                cancellationToken: cancellationToken
                            );

                            return (
                                true,
                                new EditMarkerResponse(true, CreateElementMarkerEntry(element, elementMarker))
                            );
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        });

    [McpServerTool(Name = "remove_marker")]
    [Description(
        "Removes a scene, frame, element, or property marker by markerId in one undo step. Element and property markers honor clip and layer locks. In a file session, follow with save_project."
    )]
    public ValueTask<ToolResult<RemoveMarkerResponse>> RemoveMarker(
        [Description("Marker ID from list_markers, add_marker, or read_document.")] string markerId,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            Guid id = ParseRequiredId(markerId, nameof(markerId));
            IEditingSession session = sessions.RequireSession();
            return await MutateSceneAsync(
                    session,
                    (scene, history) =>
                    {
                        (Marker marker, Element? owner) = FindMarker(scene, id);
                        if (marker is SceneMarker sceneMarker)
                        {
                            string scope = sceneMarker.IsPinned ? ScopeFrame : ScopeScene;
                            history.ExecuteInTransaction(
                                () => scene.Markers.Remove(sceneMarker),
                                CommandNames.RemoveMarker,
                                cancellationToken: cancellationToken
                            );
                            return (true, new RemoveMarkerResponse(id.ToString(), scope));
                        }

                        var elementMarker = (ElementMarker)marker;
                        Element element = owner!;
                        if (scene.IsElementLocked(element))
                            throw LockedEdit(scene, element);
                        string elementScope = elementMarker.TargetsProperty ? ScopeProperty : ScopeElement;
                        history.ExecuteInTransaction(
                            () => element.Markers.Remove(elementMarker),
                            CommandNames.RemoveMarker,
                            cancellationToken: cancellationToken
                        );
                        return (
                            true,
                            new RemoveMarkerResponse(id.ToString(), elementScope, element.Id.Value.ToString())
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        });

    private static string DefaultName(int count) => $"Marker {count + 1}";

    private static MarkerEntry CreateSceneMarkerEntry(SceneMarker marker)
    {
        Point? pos = marker.Position.Value;
        return new MarkerEntry(
            Id: marker.Id.Value.ToString(),
            Scope: pos.HasValue ? ScopeFrame : ScopeScene,
            TimeSeconds: marker.Time.Value.ToSeconds(),
            Name: marker.Name.Value,
            Note: marker.Note.Value,
            Color: marker.Color.Value.ToString(),
            Position: pos is { } p ? new MarkerPoint(p.X, p.Y) : null
        );
    }

    private static MarkerEntry CreateElementMarkerEntry(Element element, ElementMarker marker)
    {
        double elementSeconds = marker.Time.Value.ToSeconds();
        double timelineSeconds = (element.Start.Value + marker.Time.Value).ToSeconds();
        bool outOfRange = marker.Time.Value > element.Length.Value;

        if (!marker.TargetsProperty)
        {
            return new MarkerEntry(
                Id: marker.Id.Value.ToString(),
                Scope: ScopeElement,
                TimeSeconds: timelineSeconds,
                Name: marker.Name.Value,
                Note: marker.Note.Value,
                Color: marker.Color.Value.ToString(),
                ElementTimeSeconds: elementSeconds,
                ElementId: element.Id.Value.ToString(),
                ElementName: element.Name.Value,
                OutOfElementRange: outOfRange ? true : null
            );
        }

        IProperty? resolved = marker.FindTarget(element);
        CoreObject? targetOwner = resolved?.GetOwnerObject() as CoreObject;
        return new MarkerEntry(
            Id: marker.Id.Value.ToString(),
            Scope: ScopeProperty,
            TimeSeconds: timelineSeconds,
            Name: marker.Name.Value,
            Note: marker.Note.Value,
            Color: marker.Color.Value.ToString(),
            ElementTimeSeconds: elementSeconds,
            ElementId: element.Id.Value.ToString(),
            ElementName: element.Name.Value,
            ObjectId: marker.ObjectId.Value?.ToString(),
            ObjectName: targetOwner?.Name.Value,
            ObjectType: targetOwner?.GetType().Name,
            PropertyName: marker.PropertyName.Value,
            TargetResolved: resolved is not null,
            OutOfElementRange: outOfRange ? true : null
        );
    }

    private static (Marker Marker, Element? Owner) FindMarker(Scene scene, Guid markerId)
    {
        (Marker Marker, Element? Owner)? found = null;
        foreach (SceneMarker marker in scene.Markers)
        {
            if (marker.Id.Value != markerId)
                continue;
            if (found is not null)
            {
                throw ReconcileException.Rejected(
                    $"More than one marker has ID '{markerId}' in the target scene.",
                    markerId.ToString()
                );
            }

            found = (marker, null);
        }

        foreach (Element element in scene.Children)
        {
            foreach (ElementMarker marker in element.Markers)
            {
                if (marker.Id.Value != markerId)
                    continue;
                if (found is not null)
                {
                    throw ReconcileException.Rejected(
                        $"More than one marker has ID '{markerId}' in the target scene.",
                        markerId.ToString()
                    );
                }

                found = (marker, element);
            }
        }

        return found
            ?? throw new ReconcileException(
                new ToolError(
                    ErrorCode.StaleHandle,
                    $"Marker '{markerId}' was not found in the target scene.",
                    markerId.ToString(),
                    "Call list_markers to inspect current marker IDs."
                )
            );
    }

    private static (Element Element, IProperty? Property) ResolveElementAndPropertyTarget(
        Scene scene,
        Guid? elementId,
        Guid? objectId,
        string? propertyName
    )
    {
        if (elementId is { } eid)
        {
            Element element = RequireElement(scene.Children.Where(item => item.Id.Value == eid), eid);
            IProperty? prop = objectId is { } oid ? ResolvePropertyOnElement(element, oid, propertyName!) : null;
            return (element, prop);
        }

        // elementId was omitted, so objectId + propertyName must uniquely identify an element.
        Guid targetObjectId = objectId!.Value;
        var matches = new List<(Element Element, CoreObject Owner)>();
        foreach (Element element in scene.Children)
        {
            CoreObject? owner = FindObjectInElement(element, targetObjectId);
            if (owner is not null)
            {
                matches.Add((element, owner));
            }
        }

        if (matches.Count == 0)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.StaleHandle,
                    $"Object '{targetObjectId}' was not found in any element of the target scene.",
                    targetObjectId.ToString(),
                    "Pass an objectId belonging to an element in the scene from read_document_summary or read_document."
                )
            );
        }

        if (matches.Count > 1)
        {
            throw ReconcileException.Rejected(
                $"Object '{targetObjectId}' appears in more than one element; pass elementId to select which element owns the marker.",
                targetObjectId.ToString()
            );
        }

        (Element matchedElement, CoreObject matchedOwner) = matches[0];
        return (matchedElement, RequireProperty(matchedElement, matchedOwner, propertyName!));
    }

    private static IProperty ResolvePropertyOnElement(Element element, Guid objectId, string propertyName)
    {
        CoreObject? owner = FindObjectInElement(element, objectId);
        if (owner is null)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.StaleHandle,
                    $"Object '{objectId}' was not found in element '{element.Id.Value}'.",
                    objectId.ToString(),
                    "Pass an objectId belonging to an object inside the specified element (the element itself, an item in Objects, or a nested object such as Fill, Transform, or FilterEffect)."
                )
            );
        }

        return RequireProperty(element, owner, propertyName);
    }

    private static CoreObject? FindObjectInElement(Element element, Guid objectId)
    {
        foreach (CoreObject obj in ChildObjects.Walk(element, static item => item is ProjectItem).OfType<CoreObject>())
        {
            if (obj.Id.Value == objectId && obj is not ElementMarker)
            {
                return obj;
            }
        }

        return null;
    }

    private static IProperty RequireProperty(Element element, CoreObject owner, string propertyName)
    {
        foreach (IProperty property in owner.Properties)
        {
            if (string.Equals(property.Name, propertyName, StringComparison.Ordinal))
            {
                return property;
            }
        }

        throw ReconcileException.Rejected(
            $"Property '{propertyName}' was not found on '{owner.GetType().Name}' ({owner.Id.Value}) in element '{element.Id.Value}'.",
            nameof(propertyName),
            $"Call get_schema(type: '{owner.GetType().Name}') or read_document(rootId: '{owner.Id.Value}') for valid PascalCase property names."
        );
    }

    private static MediaTime ResolveElementMarkerTime(
        Scene scene,
        Element element,
        double? timeSeconds,
        double? elementTimeSeconds
    )
    {
        MediaTime localTime;
        if (elementTimeSeconds.HasValue)
        {
            localTime = ReadFrameTime(scene, elementTimeSeconds.Value, nameof(elementTimeSeconds));
            if (localTime > element.Length.Value)
            {
                throw ReconcileException.Rejected(
                    FormattableString.Invariant(
                        $"elementTimeSeconds ({localTime.ToSeconds():0.###}s) exceeds element '{element.Id.Value}' length ({element.Length.Value.ToSeconds():0.###}s)."
                    ),
                    nameof(elementTimeSeconds),
                    FormattableString.Invariant(
                        $"Use a value between 0 and {element.Length.Value.ToSeconds():0.###} seconds."
                    )
                );
            }

            return localTime;
        }

        MediaTime sceneTime = ReadFrameTime(scene, timeSeconds!.Value, nameof(timeSeconds));
        localTime = sceneTime - element.Start.Value;
        if (localTime < MediaTime.Zero || localTime > element.Length.Value)
        {
            throw ReconcileException.Rejected(
                FormattableString.Invariant(
                    $"timeSeconds ({sceneTime.ToSeconds():0.###}s) is outside element '{element.Id.Value}' range [{element.Start.Value.ToSeconds():0.###}s, {element.Range.End.ToSeconds():0.###}s]."
                ),
                nameof(timeSeconds),
                FormattableString.Invariant(
                    $"Use a timeline time within [{element.Start.Value.ToSeconds():0.###}, {element.Range.End.ToSeconds():0.###}] seconds, or pass elementTimeSeconds within [0, {element.Length.Value.ToSeconds():0.###}]."
                )
            );
        }

        return localTime;
    }

    private static Point ValidateFramePosition(Scene scene, MarkerPoint point, string paramName)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            throw ReconcileException.Rejected("position coordinates must be finite numbers.", paramName);
        }

        PixelSize size = scene.FrameSize.Value;
        if (point.X < 0 || point.Y < 0 || point.X > size.Width || point.Y > size.Height)
        {
            throw ReconcileException.Rejected(
                FormattableString.Invariant(
                    $"position ({point.X:0.##}, {point.Y:0.##}) is outside the scene frame (0..{size.Width}, 0..{size.Height})."
                ),
                paramName,
                FormattableString.Invariant(
                    $"Use scene pixel coordinates within [0, {size.Width}] x [0, {size.Height}]."
                )
            );
        }

        return new Point((float)point.X, (float)point.Y);
    }

    private static Color ParseColor(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || !Color.TryParse(value.Trim(), out Color parsed))
        {
            throw ReconcileException.Rejected(
                $"Invalid marker color '{value}'.",
                paramName,
                "Pass a hex color such as '#FFCC00' or '#FFFFCC00', or a named color such as 'Yellow', 'Red', or 'Blue'."
            );
        }

        return parsed;
    }

    private static HashSet<string>? ParseScopeFilter(string[]? scopes)
    {
        if (scopes is null || scopes.Length == 0)
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in scopes)
        {
            string normalized = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized is not (ScopeScene or ScopeFrame or ScopeElement or ScopeProperty))
            {
                throw ReconcileException.Rejected(
                    $"Unknown marker scope '{raw}'.",
                    nameof(scopes),
                    "Use any combination of 'scene', 'frame', 'element', and 'property'."
                );
            }

            set.Add(normalized);
        }

        return set;
    }

    private static void ValidateTimeWindow(double? startSeconds, double? endSeconds)
    {
        if (startSeconds.HasValue && (!double.IsFinite(startSeconds.Value) || startSeconds.Value < 0))
        {
            throw ReconcileException.Rejected(
                "startSeconds must be a finite, non-negative number.",
                nameof(startSeconds)
            );
        }

        if (endSeconds.HasValue && (!double.IsFinite(endSeconds.Value) || endSeconds.Value < 0))
        {
            throw ReconcileException.Rejected("endSeconds must be a finite, non-negative number.", nameof(endSeconds));
        }

        if (startSeconds.HasValue && endSeconds.HasValue && startSeconds.Value > endSeconds.Value)
        {
            throw ReconcileException.Rejected("startSeconds cannot be greater than endSeconds.", nameof(startSeconds));
        }
    }

    private static bool MatchesFilters(
        string scope,
        double timeSeconds,
        HashSet<string>? scopeFilter,
        double? startSeconds,
        double? endSeconds
    )
    {
        if (scopeFilter is not null && !scopeFilter.Contains(scope))
        {
            return false;
        }

        if (startSeconds.HasValue && timeSeconds < startSeconds.Value)
        {
            return false;
        }

        if (endSeconds.HasValue && timeSeconds > endSeconds.Value)
        {
            return false;
        }

        return true;
    }

    private static int ScopeOrder(string scope) =>
        scope switch
        {
            ScopeScene => 0,
            ScopeFrame => 1,
            ScopeElement => 2,
            ScopeProperty => 3,
            _ => 4,
        };

    private static Guid ParseRequiredId(string value, string paramName) =>
        Guid.TryParse(value, out Guid id) && id != Guid.Empty
            ? id
            : throw ReconcileException.Rejected($"Supply a valid non-empty GUID for {paramName}.", paramName);

    private static Guid? ParseOptionalId(string? value, string paramName) =>
        string.IsNullOrWhiteSpace(value) ? null : ParseRequiredId(value, paramName);
}
