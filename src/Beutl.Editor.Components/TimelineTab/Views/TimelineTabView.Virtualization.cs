using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Beutl.Collections.Pooled;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    private readonly Dictionary<Element, ViewportElement> _viewportEntries = [];
    private readonly List<ViewportElement> _viewportElements = [];
    private readonly List<ICompactClip> _viewportClips = [];
    private readonly HashSet<Element> _clipCandidateSet = new(ReferenceEqualityComparer.Instance);
    // The run of narrow clips a pass is gathering for the next pair of layers, which copy it.
    private readonly List<ICompactClip> _compactRun = [];
    private readonly List<UnrealizedClip> _unrealizedClips = [];
    private readonly Dictionary<(Beutl.Media.Color Color, bool ShowsMedia), (IBrush Fill, IPen Border)> _clipPaints = [];
    private bool _showsUnrealizedClips;
    private readonly Stack<ElementView> _recycledElementViews = [];
    private readonly List<CompactElementLayer> _compactLayers = [];
    private bool _viewportUpdateQueued;
    private bool _viewportOrderChanged;
    private bool _realizingElements;
    private bool _compactPaintQueued;
    private ViewportElement? _activeCompactElement;

    // Geometry is cached independently of controls, including drag previews. Testing 20,000 small
    // rectangles is cheap; constructing, binding and laying out 20,000 controls is not. Both axes
    // matter: vertical-only virtualization still realizes every clip on a densely populated row.
    private AgentEditMarks? AgentMarks => ViewModel?.EditorContext.GetService<AgentEditMarks>();

    internal void InvalidateElementViewport()
    {
        if (_viewportUpdateQueued || _realizingElements || ViewModel is null) return;
        _viewportUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _viewportUpdateQueued = false;
            UpdateElementViewport();
        }, DispatcherPriority.Render);
    }

    private void AddElement(ElementViewModel model)
    {
        _viewportEntries.Add(model.Model, new ViewportElement(model, InvalidateElementViewport, InvalidateCompactPaint));
        _viewportOrderChanged = true;
        InvalidateElementViewport();
    }

    private void RemoveElement(ElementViewModel model)
    {
        if (!_viewportEntries.Remove(model.Model, out ViewportElement? entry)) return;
        entry.Dispose();
        RecycleElement(entry);
        if (ReferenceEquals(_activeCompactElement, entry)) _activeCompactElement = null;
        RemoveScope(entry);
        _viewportOrderChanged = true;
        InvalidateElementViewport();
    }

    private void ClearElementViewport()
    {
        _activeCompactElement = null;
        foreach (ViewportElement entry in _viewportEntries.Values)
        {
            entry.Dispose();
            RecycleElement(entry);
            RemoveScope(entry);
        }
        _viewportEntries.Clear();
        _viewportElements.Clear();
        _viewportClips.Clear();
        _compactRun.Clear();
        _unrealizedClips.Clear();
        _showsUnrealizedClips = false;
        _viewportOrderChanged = false;
        foreach (CompactElementLayer layer in _compactLayers) TimelinePanel.Children.Remove(layer);
        _compactLayers.Clear();
    }

    private void RecycleElement(ViewportElement entry)
    {
        if (entry.View is not { } view) return;
        TimelinePanel.Children.Remove(view);
        view.DataContext = null;
        view.ClearValue(OpacityProperty);
        entry.View = null;
        // A bounded pool avoids rebuilding the XAML/context menus during ordinary scrolling.
        if (_recycledElementViews.Count < 256) _recycledElementViews.Push(view);
    }

    private void RemoveScope(ViewportElement entry)
    {
        if (entry.Scope is not { } scope) return;
        TimelinePanel.Children.Remove(scope);
        scope.DataContext = null;
        entry.Scope = null;
    }

    private void InvalidateCompactPaint()
    {
        if (_compactPaintQueued) return;
        _compactPaintQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _compactPaintQueued = false;
            foreach (CompactElementLayer layer in _compactLayers) layer.InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    // A clip in view needs a view model to follow a drag, however narrow it is.
    internal void RealizeClipsInView(IEnumerable<Element> elements)
    {
        if (ViewModel is not { } timeline) return;

        var viewport = new Rect(ContentScroll.Offset.X, ContentScroll.Offset.Y,
            ContentScroll.Viewport.Width, ContentScroll.Viewport.Height);
        foreach (Element element in elements)
        {
            if (timeline.FindViewModelFor(element) is null && timeline.GetElementBounds(element).Intersects(viewport))
                timeline.GetViewModelFor(element);
        }
    }

    private ElementView? RealizeCompactElement(ICompactClip clip)
    {
        if (ViewModel is null) return null;
        ViewportElement? entry = clip as ViewportElement;
        if (clip is UnrealizedClip unrealized && ViewModel.GetViewModelFor(unrealized.Element) is { } model)
        {
            _viewportEntries.TryGetValue(model.Model, out entry);
            // It has just got its entry, which is not in the viewport until a pass says so.
            UpdateElementViewport();
        }

        if (entry is not { ShowView: true }) return null;
        _activeCompactElement = entry;
        UpdateElementViewport();
        TimelinePanel.UpdateLayout();
        return entry.View;
    }

    private void OnElementPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_activeCompactElement is { } active && !active.Bounds.Contains(e.GetPosition(TimelinePanel)))
        {
            _activeCompactElement = null;
            InvalidateElementViewport();
        }
    }

    private void OnElementPointerExited(object? sender, PointerEventArgs e)
    {
        _activeCompactElement = null;
        InvalidateElementViewport();
    }

    private void UpdateElementViewport()
    {
        if (ViewModel is null || ContentScroll.Viewport.Width <= 0 || ContentScroll.Viewport.Height <= 0) return;

        var visibleViewport = new Rect(ContentScroll.Offset.X, ContentScroll.Offset.Y,
            ContentScroll.Viewport.Width, ContentScroll.Viewport.Height);
        Rect viewport = visibleViewport.Inflate(new Thickness(200, 50));

        // The clips in view may have no view model yet, and those that have none report nothing, so look for them on
        // every pass.
        using var visibleCandidates = new PooledList<Element>();
        _realizingElements = true;
        bool leftOutClips = ViewModel.RealizeElements(viewport, visibleCandidates);
        _realizingElements = false;
        UpdateViewportOrder(ViewModel.Scene);
        _showsUnrealizedClips = leftOutClips;
        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(ViewModel.Scene);

        foreach (ViewportElement entry in _viewportElements)
        {
            // One in a folded group shows only where it has time beside the group, or while it goes into the bar.
            bool isTail = entry.Model.Tail.Value is not null;
            bool isFolding = ViewModel.FoldMotion?.Clips.Contains(entry.Model.Model) == true
                             && entry.Bounds.Width >= ElementViewModel.MinimumThumbnailWidth;
            entry.ShowView = (!entry.Model.IsFoldedAway.Value || isFolding)
                             && (entry.Bounds.Intersects(viewport) || entry.View?.KeepRealized == true);
            if (entry.ShowView) entry.Model.SetFlowInputWarning(ViewModel.GetFlowInputWarning(entry.Model.Model));
            entry.ShowDetails = entry.ShowView && (entry.Bounds.Width >= ElementViewModel.MinimumThumbnailWidth
                || isTail || ReferenceEquals(entry, _activeCompactElement) || entry.View?.KeepRealized == true);
            entry.ShowScope = entry.ScopeBounds.Height > 0 && entry.ScopeBounds.Intersects(viewport);
            if (entry.ShowView || entry.ShowScope) entry.Model.IsLeftOut.Value = layers.ShouldSkip(entry.Model.Model);
            if (entry.ShowView && !entry.ShowDetails) entry.ShowsMedia = ViewModel.ShowsMedia(entry.Model.Model);
            if (!entry.ShowDetails) RecycleElement(entry);
            if (!entry.ShowView || entry.ShowDetails) entry.ClearRename();
            if (!entry.ShowScope) RemoveScope(entry);
        }

        IReadOnlyList<ICompactClip> clips = leftOutClips
            ? CollectClips(ViewModel.Scene, layers, viewport, visibleCandidates)
            : _viewportElements;
        if (!leftOutClips)
        {
            _viewportClips.Clear();
            _unrealizedClips.Clear();
        }

        // Keep scene order even when scrolling backwards or inserting clips. Overlapping clips
        // with the same ZIndex must keep the same paint/hit-test order after recycling.
        int childIndex = TimelinePanel.Children.IndexOf(overlay) + 1; // Keep the XAML decorations first.
        int layerIndex = 0;
        _compactRun.Clear();
        foreach (ICompactClip clip in clips)
        {
            if (clip is not ViewportElement entry)
            {
                _compactRun.Add(clip);
                continue;
            }

            if (entry.ShowDetails)
            {
                FlushCompactRun();
                if (entry.View is null)
                {
                    entry.View = _recycledElementViews.TryPop(out ElementView? recycled)
                        ? recycled : new ElementView();
                    entry.View.DataContext = entry.Model;
                    entry.View.ZIndex = entry.Model.IsSelected.Value ? 5 : 0;
                }
                entry.View.UseLayoutRounding = entry.Bounds.Width >= ElementViewModel.MinimumThumbnailWidth;
                if (ViewModel.FoldMotion is { } motion && motion.Clips.Contains(entry.Model.Model))
                    entry.View.Opacity = motion.Opacity;
                else
                    entry.View.ClearValue(OpacityProperty);
                Place(entry.View, childIndex++);
            }
            else if (entry.ShowView)
            {
                _compactRun.Add(clip);
                entry.Rename ??= () =>
                {
                    if (RealizeCompactElement(entry) is { }) entry.Model.RenameRequested();
                };
                entry.Model.RenameRequested = entry.Rename;
            }
            if (entry.ShowScope)
            {
                FlushCompactRun();
                entry.Scope ??= new ElementScopeView { DataContext = entry.Model.Scope };
                entry.Scope.SetViewport(visibleViewport);
                Place(entry.Scope, childIndex++);
            }
        }
        FlushCompactRun();
        while (_compactLayers.Count > layerIndex)
        {
            TimelinePanel.Children.Remove(_compactLayers[^1]);
            _compactLayers.RemoveAt(_compactLayers.Count - 1);
        }

        void FlushCompactRun()
        {
            if (_compactRun.Count == 0) return;
            for (int selection = 0; selection < 2; selection++)
            {
                if (layerIndex == _compactLayers.Count)
                    _compactLayers.Add(new CompactElementLayer(selection == 1, RealizeCompactElement));
                CompactElementLayer layer = _compactLayers[layerIndex++];
                layer.Update(_compactRun, visibleViewport);
                Place(layer, childIndex++);
            }
            _compactRun.Clear();
        }
    }

    // The clips to show in scene order, keeping overlapping clips in the paint and hit-test order they have once they have
    // view models. Uses Scene.ElementIndex candidates rather than scanning every element in the scene on each scroll frame.
    private List<ICompactClip> CollectClips(
        Scene scene, SceneLayerSnapshot layers, Rect viewport, PooledList<Element> visibleCandidates)
    {
        _viewportClips.Clear();
        _clipCandidateSet.Clear();

        for (int i = 0; i < visibleCandidates.Count; i++)
        {
            _clipCandidateSet.Add(visibleCandidates[i]);
        }

        // Include realized elements whose view/scope stays visible outside the raw layer/time query
        // (e.g. folded group tails, KeepRealized flyout anchors, or scopes extending into view).
        for (int i = 0; i < _viewportElements.Count; i++)
        {
            ViewportElement entry = _viewportElements[i];
            if ((entry.ShowView || entry.ShowDetails || entry.ShowScope)
                && _clipCandidateSet.Add(entry.Model.Model))
            {
                visibleCandidates.Add(entry.Model.Model);
            }
        }

        _clipCandidateSet.Clear();
        scene.ElementIndex.SortBySceneOrder(visibleCandidates);

        ImmutableArray<AgentEditMark> agentMarks = AgentMarks?.Marks.Value ?? [];
        int used = 0;
        for (int i = 0; i < visibleCandidates.Count; i++)
        {
            Element element = visibleCandidates[i];
            if (_viewportEntries.TryGetValue(element, out ViewportElement? entry))
            {
                _viewportClips.Add(entry);
                continue;
            }

            if (ViewModel!.Folding.Hides(element)) continue;

            Rect bounds = ViewModel.GetElementBounds(element);
            if (!bounds.Intersects(viewport)) continue;

            if (used == _unrealizedClips.Count) _unrealizedClips.Add(new UnrealizedClip());
            UnrealizedClip clip = _unrealizedClips[used++];
            bool showsMedia = ViewModel.ShowsMedia(element);
            double opacity = CompactElementLayer.ClipOpacity(
                !scene.IsElementLocked(element), ElementVisibility.IsShown(element), layers.ShouldSkip(element));
            clip.Update(element, bounds, showsMedia, GetClipPaints(element.AccentColor.Value, showsMedia), opacity,
                ViewModel.GetFlowInputWarning(element) is not null, ElementAgentMark.Find(agentMarks, element));
            _viewportClips.Add(clip);
        }

        // The rest would keep their elements alive.
        _unrealizedClips.RemoveRange(used, _unrealizedClips.Count - used);
        return _viewportClips;
    }

    private (IBrush Fill, IPen Border) GetClipPaints(Beutl.Media.Color color, bool showsMedia)
    {
        if (!_clipPaints.TryGetValue((color, showsMedia), out (IBrush Fill, IPen Border) paints))
        {
            paints = CreateClipPaints(color.ToAvaColor(), showsMedia);
            _clipPaints.Add((color, showsMedia), paints);
        }

        return paints;
    }

    // An element with pictures or a waveform is dark with a border of its color, as it is where they show.
    private static (IBrush Fill, IPen Border) CreateClipPaints(Color color, bool showsMedia)
        => showsMedia
            ? (new ImmutableSolidColorBrush(color, 0.24), new Pen(new ImmutableSolidColorBrush(color)))
            : (new ImmutableSolidColorBrush(color), new Pen(new ImmutableSolidColorBrush(ElementViewModel.GetRestBorderColor(color))));

    private void UpdateViewportOrder(Scene scene)
    {
        if (!_viewportOrderChanged) return;

        _viewportOrderChanged = false;
        _viewportElements.Clear();
        foreach (ViewportElement entry in _viewportEntries.Values)
        {
            _viewportElements.Add(entry);
        }

        scene.ElementIndex.SortBySceneOrder(_viewportElements, static entry => entry.Model.Model);
    }

    private void Place(Control control, int index)
    {
        var children = TimelinePanel.Children;
        if (index < children.Count && ReferenceEquals(children[index], control)) return;
        // Layers of runs that scrolled away stay until the end of the pass and can sit before a
        // retained view. Move it rather than detaching it, which would end its drag or menu.
        int current = children.IndexOf(control);
        if (current >= 0) children.Move(current, index);
        else children.Insert(index, control);
    }

    // A clip too narrow to show its details, painted from its element. A selected clip always has a view model.
    private sealed class UnrealizedClip : ICompactClip
    {
        public Element Element { get; private set; } = null!;

        public Rect Bounds { get; private set; }

        public bool IsSelected => false;

        public double Opacity { get; private set; }

        public bool ShowsMedia { get; private set; }

        public IBrush FillBrush { get; private set; } = Brushes.Transparent;

        public IPen RestBorderPen { get; private set; } = null!;

        public bool HasFlowInputWarning { get; private set; }

        public ElementAgentMark? AgentMark { get; private set; }

        public void Update(Element element, Rect bounds, bool showsMedia, (IBrush Fill, IPen Border) paints, double opacity,
            bool hasFlowInputWarning, ElementAgentMark? agentMark)
        {
            Element = element;
            Bounds = bounds;
            ShowsMedia = showsMedia;
            (FillBrush, RestBorderPen) = paints;
            Opacity = opacity;
            HasFlowInputWarning = hasFlowInputWarning;
            AgentMark = agentMark;
        }
    }

    internal sealed class ViewportElement : ICompactClip, IDisposable
    {
        private readonly CompositeDisposable _subscriptions = [];
        private bool _showsMedia;

        public ViewportElement(ElementViewModel model, Action invalidate, Action invalidatePaint)
        {
            Model = model;
            void Update()
            {
                Bounds = new Rect(model.BorderMargin.Value.Left, model.Margin.Value.Top,
                    Math.Max(0, model.Width.Value), model.ViewHeight.Value);
                ScopeBounds = new Rect(model.Scope.Margin.Value.Left, model.Scope.Margin.Value.Top,
                    Math.Max(0, model.Scope.Width.Value), Math.Max(0, model.Scope.Height.Value));
                invalidate();
            }

            model.Margin.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.BorderMargin.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.Width.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.ViewHeight.Skip(1).Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.IsFoldedAway.Skip(1).Subscribe(_ => invalidate()).DisposeWith(_subscriptions);
            model.Scope.Margin.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.Scope.Width.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.Scope.Height.Subscribe(_ => Update()).DisposeWith(_subscriptions);
            model.Color.Subscribe(_ =>
            {
                UpdatePaints();
                invalidatePaint();
            }).DisposeWith(_subscriptions);
            model.IsSelected.Subscribe(_ => invalidatePaint()).DisposeWith(_subscriptions);
            model.IsEnabled.Subscribe(_ => invalidatePaint()).DisposeWith(_subscriptions);
            model.IsEditable.Subscribe(_ => invalidatePaint()).DisposeWith(_subscriptions);
            model.IsLeftOut.Subscribe(_ => invalidatePaint()).DisposeWith(_subscriptions);
            model.AgentMark.Subscribe(_ => invalidatePaint()).DisposeWith(_subscriptions);
        }

        public ElementViewModel Model { get; }

        // Set in a pass, which paints the clip after it.
        public bool ShowsMedia
        {
            get => _showsMedia;
            set
            {
                if (_showsMedia == value) return;
                _showsMedia = value;
                UpdatePaints();
            }
        }

        public bool IsSelected => Model.IsSelected.Value;
        public double Opacity
            => CompactElementLayer.ClipOpacity(Model.IsEditable.Value, Model.IsEnabled.Value, Model.IsLeftOut.Value);
        public Rect Bounds { get; private set; }
        public Rect ScopeBounds { get; private set; }
        public ElementView? View { get; set; }
        public IBrush FillBrush { get; private set; } = Brushes.Transparent;
        public IPen RestBorderPen { get; private set; } = new Pen(Brushes.Transparent);
        public bool HasFlowInputWarning => Model.FlowInputWarning.Value is not null;
        public ElementAgentMark? AgentMark => Model.AgentMark.Value;
        public Action? Rename { get; set; }
        public ElementScopeView? Scope { get; set; }
        public bool ShowView { get; set; }
        public bool ShowDetails { get; set; }
        public bool ShowScope { get; set; }
        private void UpdatePaints() => (FillBrush, RestBorderPen) = CreateClipPaints(Model.Color.Value, _showsMedia);

        public void ClearRename()
        {
            if (Rename is not null && ReferenceEquals(Model.RenameRequested, Rename))
                Model.RenameRequested = () => { };
        }

        public void Dispose()
        {
            ClearRename();
            _subscriptions.Dispose();
        }
    }
}
