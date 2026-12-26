using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.VersionControl.Changes;

// An element's markers are items of the element, at their times in the scene. A marker's time counts from its
// element's start, so a marker whose own time is the same did not move, even when its element did: the element's move
// is its own item.
internal sealed partial class ElementChangeClassifier
{
    private const string MarkersKey = nameof(Element.Markers);
    private const string MarkerTimeKey = nameof(Marker.Time);
    private const string MarkerObjectIdKey = nameof(ElementMarker.ObjectId);
    private const string MarkerPropertyNameKey = nameof(ElementMarker.PropertyName);

    private void CompareMarkers(
        JsonObject oldRoot,
        JsonObject newRoot,
        JsonArray oldArray,
        JsonArray newArray,
        MediaTime oldStart,
        MediaTime newStart
    )
    {
        var (oldMarkers, oldPositions) = IdentityItems.Of(oldArray);
        var (newMarkers, newPositions) = IdentityItems.Of(newArray);

        foreach ((Guid id, JsonObject marker) in oldMarkers)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddMarker(
                    ProjectChangeKind.MarkerRemoved,
                    Strings.VersionChange_MarkerRemoved,
                    oldRoot,
                    id,
                    marker,
                    oldStart,
                    MarkersKey
                );
            }
        }

        foreach ((Guid id, JsonObject marker) in newMarkers)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                AddMarker(
                    ProjectChangeKind.MarkerAdded,
                    Strings.VersionChange_MarkerAdded,
                    newRoot,
                    id,
                    marker,
                    newStart,
                    MarkersKey
                );
                continue;
            }

            JsonObject oldMarker = oldMarkers[oldPosition].Item;
            if (!PersistedValues.TimesMatch(oldMarker[MarkerTimeKey], marker[MarkerTimeKey]))
            {
                AddMarker(
                    ProjectChangeKind.MarkerChanged,
                    Strings.VersionChange_MarkerMoved,
                    newRoot,
                    id,
                    marker,
                    newStart,
                    MarkerTimeKey,
                    ChangeValueFormatter.Time(oldStart + GetMarkerTime(oldMarker)),
                    ChangeValueFormatter.Time(newStart + GetMarkerTime(marker))
                );
            }

            if (
                !PersistedValues.Match(oldMarker[MarkerObjectIdKey], marker[MarkerObjectIdKey], typeof(Guid?))
                || !PersistedValues.Match(
                    oldMarker[MarkerPropertyNameKey],
                    marker[MarkerPropertyNameKey],
                    typeof(string)
                )
            )
            {
                (ProjectChangeValue oldTarget, ProjectChangeValue newTarget) = ChangeValueFormatter.TextPair(
                    GetMarkerTargetName(oldRoot, oldMarker),
                    GetMarkerTargetName(newRoot, marker)
                );
                AddMarker(
                    ProjectChangeKind.MarkerChanged,
                    Strings.VersionChange_MarkerTargetChanged,
                    newRoot,
                    id,
                    marker,
                    newStart,
                    MarkerObjectIdKey,
                    oldTarget,
                    newTarget
                );
            }

            Type markerType = PersistedType.Of(marker, typeof(ElementMarker)).Type ?? typeof(ElementMarker);
            SceneChangeClassifier.CompareEntry(
                oldMarker,
                marker,
                markerType,
                [MarkerTimeKey, MarkerObjectIdKey, MarkerPropertyNameKey],
                (name, oldValue, newValue) =>
                    AddMarker(
                        ProjectChangeKind.MarkerChanged,
                        Format(
                            Strings.VersionChange_MarkerChangedFormat,
                            SceneChangeClassifier.GetMemberName(markerType, name)
                        ),
                        newRoot,
                        id,
                        marker,
                        newStart,
                        name,
                        oldValue,
                        newValue
                    )
            );
        }
    }

    // root is the element on the marker's side, which names the property the marker is on.
    private void AddMarker(
        ProjectChangeKind kind,
        string title,
        JsonObject root,
        Guid id,
        JsonObject marker,
        MediaTime elementStart,
        string propertyName,
        ProjectChangeValue? oldValue = null,
        ProjectChangeValue? newValue = null
    )
    {
        var crumbs = GetMarkerTargetCrumbs(root, marker) ?? [];
        if (PersistedJson.GetString(marker, NameKey) is { Length: > 0 } name)
        {
            crumbs.Add(name);
        }

        _items.Add(
            new ProjectChange(
                kind,
                title,
                crumbs.Count == 0 ? null : string.Join(PathSeparator, crumbs),
                oldValue,
                newValue,
                elementStart + GetMarkerTime(marker),
                [],
                propertyName,
                MarkerId: id
            )
        );
    }

    private static MediaTime GetMarkerTime(JsonObject marker) =>
        PersistedJson.ReadTime(marker[MarkerTimeKey]) ?? MediaTime.Zero;

    // The property a marker is on, or the element for a marker on the element itself.
    private static string GetMarkerTargetName(JsonObject root, JsonObject marker) =>
        GetMarkerTargetCrumbs(root, marker) is { } crumbs
            ? string.Join(PathSeparator, crumbs)
            : Strings.VersionChange_Element;

    // The path of the property a marker is on, named as the comparison names it; null for a marker on the element. A
    // property whose object is gone is named alone.
    private static List<string>? GetMarkerTargetCrumbs(JsonObject root, JsonObject marker)
    {
        if (
            marker[MarkerObjectIdKey] is not JsonValue idValue
            || !idValue.TryGetValue(out string? idText)
            || !Guid.TryParse(idText, out Guid objectId)
            || PersistedJson.GetString(marker, MarkerPropertyNameKey) is not { Length: > 0 } propertyName
        )
        {
            return null;
        }

        var crumbs = new List<string>();
        Type rootType = PersistedType.Of(root, typeof(Element)).Type ?? typeof(Element);
        if (!FindObject(root, rootType, objectId, crumbs, out Type? ownerType))
        {
            return [propertyName];
        }

        crumbs.Add(PersistedMembers.DisplayName(ownerType, propertyName));
        return crumbs;
    }

    // Walks the objects below obj to the one with id, adding the name of each object on the way to crumbs.
    private static bool FindObject(JsonObject obj, Type? type, Guid id, List<string> crumbs, out Type? found)
    {
        foreach ((string name, JsonNode? value) in obj)
        {
            if (name is MarkersKey or AnimationsKey or ExpressionsKey)
            {
                continue;
            }

            if (value is JsonObject child && IsObject(child))
            {
                Type? childType = PersistedType.Of(child, PersistedMembers.ValueType(type, name)).Type;
                crumbs.Add(PersistedMembers.DisplayName(type, name));
                if (
                    (PersistedJson.TryGetId(child, out Guid childId) && childId == id)
                    || FindObject(child, childType, id, crumbs, out childType)
                )
                {
                    found = childType;
                    return true;
                }

                crumbs.RemoveAt(crumbs.Count - 1);
            }
            else if (value is JsonArray array)
            {
                Type? itemType = PersistedMembers.ItemType(type, name);
                foreach (JsonNode? item in array)
                {
                    if (item is not JsonObject itemObject || !PersistedJson.TryGetId(itemObject, out Guid itemId))
                    {
                        continue;
                    }

                    PersistedType persisted = PersistedType.Of(itemObject, itemType);
                    crumbs.Add(GetChildName(type, itemObject, persisted));
                    Type? itemFound = persisted.Type;
                    if (itemId == id || FindObject(itemObject, persisted.Type, id, crumbs, out itemFound))
                    {
                        found = itemFound;
                        return true;
                    }

                    crumbs.RemoveAt(crumbs.Count - 1);
                }
            }
        }

        found = null;
        return false;
    }
}
