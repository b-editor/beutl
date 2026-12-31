using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The markers on the property: a badge on the button while there are any, their names and notes in its tip, an item that
// adds one at the playhead, and an item for each that edits it.
public sealed partial class PropertyEditorMenu
{
    private readonly BehaviorSubject<string?> _markerTip = new(null);
    // What RefreshMarkerItems put after addMarkerItem, which the next opening replaces.
    private readonly List<object> _markerItems = [];
    // What FollowMarkers follows for the editor the menu has now.
    private IDisposable? _markerSubscription;
    private ElementMarker[] _markers = [];

    // The element whose markers the menu shows. None where the editor edits no element, or edits the copy that stands for
    // several, whose markers are not any one element's.
    private static Element? MarkedElement(PropertyEditorViewModel model)
        => model is { IsDisposed: false, EditsSeveralElements: false } ? model.GetService<Element>() : null;

    // The properties the row edits. A marker on any of them shows on it, and one added from it goes on the first. None can be on
    // the scene's value in a placement.
    private static IProperty[] MarkedProperties(PropertyEditorViewModel model)
    {
        IProperty[] properties = model.PropertyAdapter.GetEngineProperty() is { } property
            ? [property]
            : [.. model.EditedProperties.Select(adapter => adapter.GetEngineProperty()).OfType<IProperty>()];
        return properties.Any(SceneInputValue.IsDraft) ? [] : properties;
    }

    // Shows the markers of the editor the menu is given, until it is given another one or that one is disposed.
    private void FollowMarkers(PropertyEditorViewModel? dataContextModel)
    {
        _markerSubscription?.Dispose();
        _markerSubscription = null;
        if (dataContextModel is null)
        {
            ShowMarkers([]);
            return;
        }

        var following = new SerialDisposable();
        var subscriptions = new CompositeDisposable(following);
        _markerSubscription = subscriptions;
        dataContextModel.Own(subscriptions);
        PropertyEditorViewModel model = RowEditor(dataContextModel);
        if (model is { IsDisposed: false } && model.GetService<IPlacedSceneInputCommands>() is { } placed)
        {
            // The same editor stays when the value becomes the placement's, which a marker can be on. Only the markers are
            // followed anew then: a subscription to IsChanged made while its change is told is told of it as well, so where
            // two menus renewed theirs like that, telling it never ended.
            subscriptions.Add(placed.IsChanged.Skip(1).Subscribe(_ => following.Disposable = SubscribeMarkers(dataContextModel)));
        }

        following.Disposable = SubscribeMarkers(dataContextModel);
    }

    // Shows the markers on what the row edits now and follows them until the result is disposed.
    private IDisposable? SubscribeMarkers(PropertyEditorViewModel dataContextModel)
    {
        PropertyEditorViewModel model = RowEditor(dataContextModel);
        if (MarkedElement(model) is not { } element
            || MarkedProperties(model) is not { Length: > 0 } properties)
        {
            ShowMarkers([]);
            return null;
        }

        Dictionary<ElementMarker, IDisposable>? watched = null;
        var markers = (INotifyCollectionChanged)element.Markers;

        void Refresh()
        {
            if (element.Markers.Count == 0)
            {
                if (_markers.Length > 0)
                    ShowMarkers([]);
                return;
            }

            ShowMarkers([.. element.Markers.Where(marker => properties.Any(marker.IsOn))]);
        }

        void Watch()
        {
            if (watched is not null)
            {
                foreach (ElementMarker gone in watched.Keys.Where(marker => !element.Markers.Contains(marker)).ToArray())
                {
                    if (watched.Remove(gone, out IDisposable? subscription)) subscription.Dispose();
                }
            }

            if (element.Markers.Count == 0) return;

            watched ??= new Dictionary<ElementMarker, IDisposable>(ReferenceEqualityComparer.Instance);
            foreach (ElementMarker marker in element.Markers)
            {
                if (watched.ContainsKey(marker)) continue;

                // What decides whether the marker is on the property, and what the badge and the tip show of it.
                watched[marker] = new CompositeDisposable(
                    marker.ObjectId.GetObservable().Skip(1).Subscribe(_ => Refresh()),
                    marker.PropertyName.GetObservable().Skip(1).Subscribe(_ => Refresh()),
                    marker.Name.GetObservable().Skip(1).Subscribe(_ => Refresh()),
                    marker.Note.GetObservable().Skip(1).Subscribe(_ => Refresh()),
                    marker.Color.GetObservable().Skip(1).Subscribe(_ => Refresh()));
            }
        }

        void OnMarkersChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            Watch();
            Refresh();
        }

        markers.CollectionChanged += OnMarkersChanged;
        if (element.Markers.Count > 0)
        {
            Watch();
            Refresh();
        }
        else if (_markers.Length > 0)
        {
            ShowMarkers([]);
        }
        return Disposable.Create(() =>
        {
            markers.CollectionChanged -= OnMarkersChanged;
            if (watched is not null)
            {
                foreach (IDisposable subscription in watched.Values) subscription.Dispose();
                watched.Clear();
            }
        });
    }

    private void ShowMarkers(ElementMarker[] markers)
    {
        _markers = markers;
        markerBadge.IsVisible = markers.Length > 0;
        markerBadge.Fill = markers.Length > 0 ? new ImmutableSolidColorBrush(markers[0].Color.Value.ToAvaColor()) : null;
        _markerTip.OnNext(DescribeMarkers(markers));
    }

    // A heading, then a line for each marker: its name, and its note when it has one.
    private static string? DescribeMarkers(ElementMarker[] markers)
    {
        if (markers.Length == 0) return null;

        var text = new StringBuilder(Strings.Markers);
        foreach (ElementMarker marker in markers)
        {
            text.AppendLine().Append("- ").Append(MarkerLabel(marker));
            if (!string.IsNullOrWhiteSpace(marker.Note.Value))
                text.Append(": ").Append(marker.Note.Value);
        }

        return text.ToString();
    }

    private static string MarkerLabel(Marker marker)
        => string.IsNullOrWhiteSpace(marker.Name.Value) ? UndisplayableDataStrings.Marker : marker.Name.Value;

    // The state lines of the button's tip, then the markers'.
    private static string? JoinTips(string? state, string? markers)
        => state is null ? markers : markers is null ? state : $"{state}\n{markers}";

    private void RefreshMarkerItems(FAMenuFlyout menu)
    {
        if (markerSeparator is null || addMarkerItem is null) return;

        foreach (object item in _markerItems)
        {
            menu.Items.Remove(item);
        }

        _markerItems.Clear();
        PropertyEditorViewModel? model = DataContext is PropertyEditorViewModel dataModel ? RowEditor(dataModel) : null;
        Element? element = model is not null ? MarkedElement(model) : null;
        bool available = element is not null && MarkedProperties(model!).Length > 0;
        markerSeparator.IsVisible = available;
        addMarkerItem.IsVisible = available;
        if (!available) return;

        bool editable = model!.CanEditProperty.Value;
        addMarkerItem.IsEnabled = editable;
        int index = menu.Items.IndexOf(addMarkerItem) + 1;
        foreach (ElementMarker marker in _markers)
        {
            var item = new FAMenuFlyoutItem
            {
                Text = MarkerLabel(marker),
                IconSource = new FluentIconSource { Icon = Icon.Flag },
                IsEnabled = editable,
            };
            if (!string.IsNullOrWhiteSpace(marker.Note.Value))
                ToolTip.SetTip(item, marker.Note.Value);

            item.Click += (_, _) => ShowMarkerEditor(model, element!, marker);
            menu.Items.Insert(index++, item);
            _markerItems.Add(item);
        }
    }

    private void AddMarker_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PropertyEditorViewModel dataModel) return;
        PropertyEditorViewModel model = RowEditor(dataModel);
        if (model is not { CanEditProperty.Value: true }
            || MarkedElement(model) is not { } element
            || MarkedProperties(model) is not [var property, ..]
            || model.GetService<HistoryManager>() is not { } history
            || model.GetService<IEditorClock>() is not { } clock)
        {
            return;
        }

        ElementMarker marker = MarkerEditing.AddElementMarker(element, clock.CurrentTime.Value, property, history);
        // The menu closes on the click, and the marker's editor opens over the row once it has.
        Dispatcher.UIThread.Post(() => ShowMarkerEditor(model, element, marker), DispatcherPriority.Loaded);
    }

    private void ShowMarkerEditor(PropertyEditorViewModel model, Element element, ElementMarker marker)
    {
        if (model.IsDisposed || DataContext is not PropertyEditorViewModel dataModel
            || !ReferenceEquals(RowEditor(dataModel), model)
            || !this.IsAttachedToVisualTree() || !element.Markers.Contains(marker)
            || model.GetService<HistoryManager>() is not { } history)
        {
            return;
        }

        MarkerEditing.ShowEditFlyout(marker, this, new Rect(Bounds.Size), history, () =>
        {
            element.Markers.Remove(marker);
            history.Commit(CommandNames.RemoveMarker);
        }, AgentReviewSession.SenderOf(model.GetService<IEditorContext>(), marker), placementMode: PlacementMode.BottomEdgeAlignedRight);
    }
}
