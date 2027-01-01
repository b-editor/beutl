using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Helpers;

// Adding markers and editing them in a MarkerEditFlyout, the same wherever a marker is shown.
internal static class MarkerEditing
{
    // The name a new marker gets, numbered after the markers already in its list, as Toggle marker names one.
    internal static string DefaultName(int count) => MarkerNames.GetDefault(count);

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

    // Opens the menu of a marker at the pointer: its editor, which a click on the marker opens as well, and Delete.
    internal static FAMenuFlyout ShowMenu(Control anchor, Action edit, Action remove)
    {
        var editItem = new FAMenuFlyoutItem { Text = Strings.EditMenu, IconSource = new FluentIconSource { Icon = Icon.Edit } };
        // The menu closes on the click, and the editor opens once it has.
        editItem.Click += (_, _) => Dispatcher.UIThread.Post(edit, DispatcherPriority.Loaded);
        var deleteItem = new FAMenuFlyoutItem { Text = Strings.Delete, IconSource = new FluentIconSource { Icon = Icon.Delete } };
        deleteItem.Click += (_, _) => remove();
        var menu = new FAMenuFlyout { Items = { editItem, deleteItem } };
        menu.ShowAt(anchor, true);
        return menu;
    }

    // Opens the editor of the marker's name, color and note at placement in anchor. The values apply as they are typed
    // and become one history entry when the flyout closes. Delete takes the marker away with remove, which commits. send,
    // when given, sends the marker to the agent with what was typed.
    internal static MarkerEditFlyout ShowEditFlyout(
        Marker marker,
        Control anchor,
        Rect placement,
        HistoryManager history,
        Action remove,
        Action? send,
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
            CanSend = send is not null,
            Placement = placementMode,
        };

        // What the editor last wrote to each value. It writes only a value that changed in it, so a value it leaves alone
        // keeps what something else, such as an agent's edit, gives it while the editor is open.
        string appliedName = initialName;
        string appliedNote = initialNote;
        Beutl.Media.Color appliedColor = initialColor;

        void Apply(string name, string note, Beutl.Media.Color color)
        {
            if (name != appliedName)
            {
                appliedName = name;
                marker.Name.Value = name;
            }

            if (note != appliedNote)
            {
                appliedNote = note;
                marker.Note.Value = note;
            }

            if (color != appliedColor)
            {
                appliedColor = color;
                marker.Color.Value = color;
            }
        }

        // A text box can report its text after the flyout has closed; what it closed with was applied then.
        flyout.ValuesChanged += (_, values) =>
        {
            if (deleted || closed) return;
            Apply(values.Name, values.Note, values.Color.ToBtlColor());
        };

        flyout.DeleteRequested += (_, _) =>
        {
            // Changes typed before Delete are dropped, so the history holds the removal alone.
            Apply(initialName, initialNote, initialColor);
            deleted = true;
            remove();
        };

        bool sent = false;
        flyout.SendRequested += (_, _) => sent = true;
        flyout.Closed += (_, _) =>
        {
            if (deleted) return;
            closed = true;
            // The values the flyout closed with: those typed when it was confirmed, the first ones when it was dismissed.
            Apply(flyout.MarkerName, flyout.Note, flyout.Color.ToBtlColor());
            if (appliedName != initialName || appliedNote != initialNote || appliedColor != initialColor)
            {
                history.Commit(CommandNames.EditMarker);
            }

            if (sent) send?.Invoke();
        };

        // Anchored to the marker while letting the native popup resize as the note grows.
        flyout.Popup.PlacementRect = placement;
        flyout.ShowAt(anchor);
        return flyout;
    }
}
