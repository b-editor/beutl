using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Narration;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels;

public partial class EditViewModel : ISceneLocator
{
    void ISceneLocator.Locate(SceneLocation location, SceneLocateOptions options)
    {
        if (IsDisposingOrDisposed) return;
        Scene scene = location.Scene;
        if (ReferenceEquals(scene, Scene))
        {
            LocateInScene(location, options);
        }
        else if (scene.Uri is not null)
        {
            EditorService.ActivateTabItem(scene);
            if (EditorService.TryGetTabItem(scene, out var tab) && tab.Context.Value is EditViewModel editor)
                editor.LocateInScene(location, options);
        }
    }

    private void LocateInScene(SceneLocation location, SceneLocateOptions options)
    {
        if (IsDisposingOrDisposed || !IsEnabled.Value) return;
        IEditorClock clock = this.GetRequiredService<IEditorClock>();
        if (location.Element is not { } element || !Scene.Children.Contains(element))
        {
            LocateWithoutElement(location, options, clock);
            return;
        }

        IEditorSelection selection = this.GetRequiredService<IEditorSelection>();
        if (options.HasFlag(SceneLocateOptions.RevealProperties))
        {
            selection.Select(element, notifyIfSelected: true);
        }
        else
        {
            // The property tab retargets without coming to the front, so a tab that shares its dock stays visible.
            KeepingFrontTabs(() => selection.Select(element, notifyIfSelected: true));
        }

        if (!Player.IsPlaying.Value)
        {
            MediaTime current = clock.CurrentTime.Value;
            if (location.Time is { } time)
            {
                clock.Seek(time);
            }
            else if (location.Animation is { } animation && location.KeyFrame is { } keyFrame)
            {
                clock.Seek(animation.ToScene(keyFrame.KeyTime.Value));
            }
            else if (current < element.Range.Start || current >= element.Range.End)
            {
                MediaTime last = (element.Range.End - new MediaTime(1))
                    .RoundToFrame(Player.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
                clock.Seek(current < element.Range.Start || last < element.Range.Start ? element.Range.Start : last);
            }
        }

        LocateOnTimeline(element.Range, element.ZIndex.Value, element);
        Player.QueuePreviewRender();

        if (location.TransitionEdge is { } edge)
        {
            if (options.HasFlag(SceneLocateOptions.OpenTransitionEditor))
                this.GetRequiredService<ITransitionEditorService>().Edit(element, edge);
        }
        else if (location.Animation is { } keyAnimation && location.KeyFrame is not null)
        {
            RevealProperties(location, element, options);
            if (options.HasFlag(SceneLocateOptions.OpenGraphEditor))
                OpenGraphEditor(element, keyAnimation);
        }
        else if (location.RootGraph is { } root && location.ContainingGraph is { } containing)
        {
            if (options.HasFlag(SceneLocateOptions.OpenNodeGraph))
                OpenNodeGraph(root, containing, location.GraphNode);
        }
        else
        {
            RevealProperties(location, element, options);
        }
    }

    private void LocateWithoutElement(SceneLocation location, SceneLocateOptions options, IEditorClock clock)
    {
        if (location.Marker is { } marker && Scene.Markers.Contains(marker))
        {
            MediaTime time = marker.Time.Value;
            if (!Player.IsPlaying.Value) clock.Seek(time);
            LocateOnTimeline(new TimeRange(time, new MediaTime(1)), null);
        }
        else if (location.Layer is { } layer && Scene.Layers.Contains(layer))
        {
            LocateOnTimeline(new TimeRange(clock.CurrentTime.Value, new MediaTime(1)), layer.ZIndex.Value);
        }
        else if (location.Range is { } range)
        {
            if (!Player.IsPlaying.Value) clock.Seek(location.Time ?? range.Start);
            LocateOnTimeline(range, location.LayerNumber, flashRange: true);
        }
        else if (location is { Element: null, Time: { } moment })
        {
            if (!Player.IsPlaying.Value) clock.Seek(moment);
            LocateOnTimeline(new TimeRange(moment, new MediaTime(1)), null);
        }
        // An element that has left the scene, given without a marker, layer or span, shows nothing.
        // Only a location of the scene itself opens its settings.
        else if (location.Element is null && (options & SceneLocateOptions.RevealDetails) != 0)
        {
            ScenePanelHelper.Show(this);
        }
    }

    private void OpenGraphEditor(Element element, IKeyFrameAnimation animation)
    {
        GraphEditorTabViewModel graphEditor = GraphEditorTabViewModel.FindReusable(this, element, animation)
                                               ?? new GraphEditorTabViewModel(this);
        graphEditor.Element.Value = element;
        graphEditor.Select(animation);
        if (!OpenToolTab(graphEditor)) graphEditor.Dispose();
    }

    private void OpenNodeGraph(GraphModel root, GraphModel containing, GraphNode? node)
    {
        NodeGraphTabViewModel nodeGraph = ToolTabReuse.Find<NodeGraphTabViewModel>(
            this, tab => tab.Model.Value == root, tab => tab.Model.Value is null, retargetAnyOpen: true)
            ?? new NodeGraphTabViewModel(this);
        nodeGraph.Model.Value = root;
        nodeGraph.NavigateTo(containing);
        if (node is not null) nodeGraph.NodeGraph.Value?.RevealNode(node);
        if (!OpenToolTab(nodeGraph)) nodeGraph.Dispose();
    }

    private void RevealProperties(SceneLocation location, Element element, SceneLocateOptions options)
    {
        bool toFront = options.HasFlag(SceneLocateOptions.RevealProperties);
        if ((toFront || options.HasFlag(SceneLocateOptions.RevealVisibleProperties))
            && (location.PropertyOwner ?? location.TargetObject) is { } target)
            RevealElementProperty(element, target, location.PropertyName, toFront);
    }

    internal void RevealElementProperty(Element element, CoreObject target, string? propertyName, bool toFront = true)
    {
        // Selecting the element also opens or retargets its property tab, including when it was closed.
        if (FindToolTab<ElementPropertyTabViewModel>(tab => tab.Element.Value == element) is not { } properties)
            return;

        if (toFront)
            OpenToolTab(properties);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsDisposingOrDisposed && properties.Element.Value == element)
                properties.Reveal(target, propertyName);
        }, DispatcherPriority.Loaded);
    }

    // flashRange flashes the span on the layer, for a place whose object is gone and so has no clip to flash.
    internal void LocateOnTimeline(TimeRange range, int? layer, Element? element = null, bool flashRange = false)
    {
        ShowTimeline();
        // A scene or a timeline that was just opened needs a view before it can scroll and flash.
        Dispatcher.UIThread.Post(() =>
        {
            if (IsDisposingOrDisposed || FindToolTab<TimelineTabViewModel>() is not { } target) return;
            target.PendingLocate.Value = (range, layer, element, flashRange);
        }, DispatcherPriority.Loaded);
    }

    private void ShowTimeline()
    {
        if (FindToolTab<TimelineTabViewModel>() is { } timeline)
            OpenToolTab(timeline);
        else
            DockHost.OpenToolTabFromExtension(TimelineTabExtension.Instance, target: null);
    }

    // The bar of the recording is over the timeline.
    internal void RecordNarration()
    {
        if (this.GetService<NarrationSession>() is not { } session) return;

        if (session.State.Value == NarrationState.Off) ShowTimeline();
        session.Advance();
    }
}
