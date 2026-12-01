using Avalonia;
using Avalonia.Controls;
using Beutl.Controls;
using Beutl.Editor.Components.Views;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.Helpers;

// Adding markers and editing them in a MarkerEditFlyout, the same wherever a marker is shown.
internal static class MarkerEditing
{
    // The name a new marker gets, numbered after the markers already in its list, as Toggle marker names one.
    internal static string DefaultName(int count) => $"Marker {count + 1}";

    // The frame of sceneTime as a time from the element's start, kept inside the element.
    internal static MediaTime ToElementTime(Element element, MediaTime sceneTime)
    {
        if (element.FindHierarchicalParent<Scene>() is { } scene)
        {
            sceneTime = sceneTime.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        }

        MediaTime time = sceneTime - element.Start.Value;
        if (time < MediaTime.Zero) return MediaTime.Zero;
        return time > element.Length.Value ? element.Length.Value : time;
    }

    // Adds a marker to element at the frame of sceneTime, on property when one is given, as one history entry.
    internal static ElementMarker AddElementMarker(Element element, MediaTime sceneTime, IProperty? property, HistoryManager history)
    {
        var marker = new ElementMarker(ToElementTime(element, sceneTime), DefaultName(element.Markers.Count));
        if (property != null)
            marker.SetTarget(property);

        element.Markers.Add(marker);
        history.Commit(CommandNames.AddMarker);
        return marker;
    }

    // What a marker on an element is on, such as "Width · Rectangle", or null for one on the element itself. A marker
    // whose property is gone is on the element.
    internal static string? DescribeTarget(ElementMarker marker, Element element)
    {
        if (marker.FindTarget(element) is not { } property) return null;

        string name = Property.GetLocalizedName(property);
        return property.GetOwnerObject() is { } owner
            ? $"{name} · {TypeDisplayHelpers.GetLocalizedName(owner.GetType())}"
            : name;
    }

    // Opens the editor of the marker's name, color and note at placement in anchor. The values apply as they are typed
    // and become one history entry when the flyout closes. Delete takes the marker away with remove, which commits.
    internal static MarkerEditFlyout ShowEditFlyout(
        Marker marker,
        Control anchor,
        Rect placement,
        HistoryManager history,
        Action remove,
        string? caption = null,
        PlacementMode placementMode = PlacementMode.BottomEdgeAlignedLeft)
    {
        string initialName = marker.Name.Value;
        string initialNote = marker.Note.Value;
        Beutl.Media.Color initialColor = marker.Color.Value;
        bool deleted = false;
        bool closed = false;

        var flyout = new MarkerEditFlyout
        {
            Caption = caption ?? string.Empty,
            MarkerName = initialName,
            Note = initialNote,
            Color = initialColor.ToAvaColor(),
            Placement = placementMode,
        };

        void Apply(string name, string note, Avalonia.Media.Color color)
        {
            marker.Name.Value = name;
            marker.Note.Value = note;
            marker.Color.Value = color.ToBtlColor();
        }

        // A text box can report its text after the flyout has closed; what it closed with was applied then.
        flyout.ValuesChanged += (_, values) =>
        {
            if (deleted || closed) return;
            Apply(values.Name, values.Note, values.Color);
        };

        flyout.DeleteRequested += (_, _) =>
        {
            // Changes typed before Delete are dropped, so the history holds the removal alone.
            marker.Name.Value = initialName;
            marker.Note.Value = initialNote;
            marker.Color.Value = initialColor;
            deleted = true;
            remove();
        };

        flyout.Closed += (_, _) =>
        {
            if (deleted) return;
            closed = true;
            // The values the flyout closed with: those typed when it was confirmed, the first ones when it was dismissed.
            Apply(flyout.MarkerName, flyout.Note, flyout.Color);
            if (marker.Name.Value != initialName
                || marker.Note.Value != initialNote
                || marker.Color.Value != initialColor)
            {
                history.Commit(CommandNames.EditMarker);
            }
        };

        // Anchored to the marker while letting the native popup resize as the note grows.
        flyout.Popup.PlacementRect = placement;
        flyout.ShowAt(anchor);
        return flyout;
    }
}
