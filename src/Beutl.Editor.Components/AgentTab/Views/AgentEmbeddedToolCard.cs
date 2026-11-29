using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

// The tool node: one of Beutl's tool tabs, its own view model and view, live in the card. The tool exists only while the
// card is in the visual tree; each time it is shown the card makes it again from the node's settings. A monitor (scopes,
// the audio visualizer) computes only while the Agent tab's live slots give it one: while it is shown, in sight, and among
// the latest monitors; otherwise it shows its last frame under a button that resumes it. A target-bound tool (color
// grading) stays on the node's target, found again by id, unless the user lets it follow the selection; a target it cannot
// find shows a read-only note, and only a target it had found and lost is retried, when that object comes back.
internal sealed class AgentEmbeddedToolCard : Border, IAgentLiveMonitor
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentEmbeddedToolCard>();

    private readonly AgentUiToolNode _node;
    private readonly Action<AgentUiAction, Control> _invokeAction;
    private readonly AgentEmbeddableTool? _tool;
    private readonly StackPanel _content = new() { Spacing = AgentCardChrome.SectionSpacing };
    private readonly ToolBody _body = new() { ClipToBounds = true };
    private readonly List<IHierarchical> _watched = [];
    // What the pinned target last resolved to, so that undoing its removal brings the tool back.
    private IHierarchical[] _lastKnown = [];
    // The target the user pinned the card to after following the selection. It lives as long as the card.
    private AgentUiToolTarget? _pinnedByUser;
    // The tool's settings as the user left them, kept while the tool is made again.
    private JsonObject? _settings;
    private bool _follow;
    private AgentTabViewModel? _owner;
    private IEditorContext? _editor;
    private IToolContext? _context;
    private Control? _view;
    private CoreObject? _target;
    private IDisposable? _selection;
    private IDisposable? _heightInputs;
    // Collapsing a turn or a tool group hides an ancestor; Avalonia does not tell a control that it went out of sight.
    private readonly List<IDisposable> _ancestorVisibility = [];
    private RenderTargetBitmap? _snapshot;
    private TextBlock? _caption;
    private TextBlock? _message;
    private Button? _jump;
    private Button? _open;
    private Rect _viewport;
    private bool _registered;
    private bool _live;
    private bool _releasing;
    private IDisposable? _historyWatch;
    private bool _rebindPending;

    public AgentEmbeddedToolCard(AgentUiToolNode node, Action<AgentUiAction, Control> invokeAction)
    {
        _node = node;
        _invokeAction = invokeAction;
        _tool = AgentEmbeddableToolRegistry.Find(node.ToolId);
        _follow = node.FollowSelection;
        Order = AgentEmbeddedToolLiveSlots.NextOrder();
        // Part of the card it is on, with no frame or fill of its own.
        Child = _content;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        Build(owner: null);
    }

    public long Order { get; private set; }

    internal AgentEmbeddableTool? Tool => _tool;

    internal IToolContext? Context => _context;

    internal CoreObject? Target => _target;

    internal bool IsLive => _live;

    internal bool IsFollowingSelection => _follow;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        foreach (Visual ancestor in this.GetVisualAncestors())
        {
            _ancestorVisibility.Add(ancestor.GetPropertyChangedObservable(IsVisibleProperty)
                .Subscribe(_ => UpdateEligibility()));
        }
        Build(FindOwner());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (IDisposable subscription in _ancestorVisibility)
            subscription.Dispose();
        _ancestorVisibility.Clear();
        Release();
        _lastKnown = [];
        _content.Children.Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            UpdateEligibility();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateEligibility();
    }

    // Takes a live slot from the oldest live monitor.
    internal void Resume()
    {
        Order = AgentEmbeddedToolLiveSlots.NextOrder();
        _owner?.EmbeddedToolSlots.Update();
    }

    internal bool OpenInTab()
        => _tool is not null && _editor is not null && _context is not null && (!_tool.IsTargetBound || _target is not null)
            && _tool.OpenInTab(_editor, _context);

    internal void SetFollowSelection(bool follow)
    {
        if (follow == _follow || _tool is not { IsTargetBound: true })
            return;

        // Pinning keeps what the card shows now.
        if (!follow && _target is not null)
        {
            Element? element = (_target as IHierarchical)?.FindHierarchicalParent<Element>();
            _pinnedByUser = new AgentUiToolTarget(_target.Id.Value.ToString("D"), element?.Id.Value.ToString("D"), _node.Target?.SceneId);
        }

        _follow = follow;
        BindTarget();
    }

    // Monitors only: whether it is live is the slots' to decide; this is the view it shows for that.
    public void SetLive(bool live)
    {
        if (_context is null || _view is null || _tool is not { IsMonitor: true })
        {
            _live = false;
            return;
        }
        if (live == _live && _body.Children.Count > 0)
            return;

        if (!live && _live && !_releasing)
            CaptureSnapshot();
        _live = live;
        _body.Children.Clear();
        if (live)
        {
            _body.Children.Add(_view);
            DisposeSnapshot();
            _context.IsSelected.Value = true;
        }
        else
        {
            _context.IsSelected.Value = false;
            _body.Children.Add(CreatePausedOverlay());
        }

        Classes.Set("agent-tool-live", live);
        Classes.Set("agent-tool-paused", !live);
    }

    private AgentTabViewModel? FindOwner()
        => this.GetVisualAncestors().OfType<Control>().Select(control => control.DataContext)
            .OfType<AgentTabViewModel>().FirstOrDefault();

    private void Build(AgentTabViewModel? owner)
    {
        Release();
        _content.Children.Clear();
        _owner = owner;
        _editor = owner?.EmbeddedToolEditor;
        _content.Children.Add(CreateHeader());
        // A short state; why the tool cannot show is the note's tooltip.
        Control note = AgentCardChrome.Note("ToolMessage", Icon.PlugDisconnected, string.Empty, string.Empty);
        note.Name = "ToolNote";
        note.IsVisible = false;
        _message = note.GetLogicalDescendants().OfType<TextBlock>().First();
        _content.Children.Add(note);
        _body.HeightForWidth = width => _tool is null ? 0 : _view is { } view ? _tool.GetViewHeight(view, width) : _tool.ViewHeight;
        _body.IsVisible = false;
        _content.Children.Add(_body);

        if (_tool is null || _editor is null)
        {
            ShowNote(AgentStrings.SurfaceToolNotShown, AgentStrings.SurfaceToolUnavailable);
            return;
        }

        try
        {
            _context = _tool.CreateContext(_editor);
            _view = _context is null ? null : _tool.CreateView(_editor);
            _heightInputs = _context is null ? null
                : _tool.HeightInputsChanged(_context)?.Subscribe(_ => Dispatcher.UIThread.Post(_body.Remeasure));
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not embed the {ToolId} tool in an agent Generative UI card.", _tool.ToolId);
        }
        if (_context is null || _view is null)
        {
            _context?.Dispose();
            _context = null;
            _view = null;
            ShowNote(AgentStrings.SurfaceToolNotShown, AgentStrings.SurfaceToolUnavailable);
            return;
        }

        _settings ??= _tool.ToSettings(_node.Config);
        _context.ReadFromJson((JsonObject)_settings.DeepClone());
        _view.DataContext = _context;
        _view.HorizontalAlignment = HorizontalAlignment.Stretch;
        _view.VerticalAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(this, Title);

        if (_tool.IsTargetBound)
        {
            BindTarget();
            if (_editor.GetService<IEditorSelection>() is { } selection)
                _selection = selection.SelectedObject.Subscribe(_ => OnSelectionChanged());
        }
        else
        {
            _body.IsVisible = true;
            SetCaption(null);
            if (_tool.IsMonitor)
            {
                _body.Children.Add(CreatePausedOverlay());
                Classes.Set("agent-tool-paused", true);
                UpdateEligibility();
            }
            else
            {
                _body.Children.Add(_view);
                _context.IsSelected.Value = true;
            }
        }
    }

    private string Title => _node.Label ?? _tool?.DisplayName ?? _node.ToolId;

    private void BindTarget()
    {
        if (_tool is null || _context is null || _owner is null)
            return;

        if (_follow)
        {
            ApplyTarget(_tool.FindTarget(_editor?.GetService<IEditorSelection>()?.SelectedObject.Value), null);
            return;
        }

        AgentUiToolTarget? pinned = _pinnedByUser ?? _node.Target;
        AgentLiveObject? live = pinned is null ? null : _owner.FindToolTarget(pinned);
        CoreObject? target = _tool.FindTarget(live?.Object);
        ApplyTarget(target, live?.Object);
    }

    private void OnSelectionChanged()
    {
        if (_follow && _tool is not null && _context is not null)
            ApplyTarget(_tool.FindTarget(_editor?.GetService<IEditorSelection>()?.SelectedObject.Value), null);
    }

    // owner is the object the pinned target named, when it differs from the target, such as the element holding it.
    private void ApplyTarget(CoreObject? target, CoreObject? owner)
    {
        if (_tool is null || _context is null)
            return;

        Unwatch();
        _target = target;
        _tool.SetTarget(_context, target, pinned: !_follow);
        if (target is not null)
        {
            _lastKnown = owner is IHierarchical holder && !ReferenceEquals(owner, target) && target is IHierarchical effect
                ? [holder, effect]
                : target is IHierarchical single ? [single] : [];
            if (!_follow)
            {
                foreach (IHierarchical item in _lastKnown)
                    Watch(item, attached: false);
            }
            else if (target is IHierarchical followed)
            {
                Watch(followed, attached: false);
            }

            HideNote();
            _body.IsVisible = true;
            if (_body.Children.Count == 0)
                _body.Children.Add(_view!);
            _context.IsSelected.Value = true;
            SetCaption(GetTargetName(target));
        }
        else
        {
            if (!_follow)
            {
                foreach (IHierarchical item in _lastKnown)
                    Watch(item, attached: true);
                // A card first shown while its pinned target is gone, whether the object or only its effect is missing, has
                // nothing to watch, so it follows the scene history until the tool can bind again. The card shows no tool
                // then, so checking after each change rebuilds nothing until the target is back.
                if (_lastKnown.Length == 0 && (_pinnedByUser ?? _node.Target) is { } missing && _owner is { } tab
                    && _tool is { } tool && tab.SceneHistoryChanged is { } historyChanged)
                {
                    _historyWatch = historyChanged.Subscribe(_ => Dispatcher.UIThread.Post(() =>
                    {
                        if (this.IsAttachedToVisualTree() && tool.FindTarget(_owner?.FindToolTarget(missing)?.Object) is not null)
                            ScheduleRebuild();
                    }, DispatcherPriority.Background));
                }
            }

            _context.IsSelected.Value = false;
            _body.IsVisible = false;
            _body.Children.Clear();
            if (_follow)
                ShowNote(AgentStrings.SurfaceToolNothingSelected, AgentStrings.SurfaceToolNoSelection);
            else
                ShowNote(AgentStrings.SurfaceNotFound, AgentStrings.SurfaceToolTargetUnavailable);
            SetCaption(null);
        }

        Classes.Set("agent-tool-target-live", target is not null);
        Classes.Set("agent-tool-target-unavailable", target is null);
        if (_jump is not null)
        {
            _jump.IsVisible = target is not null;
            if (target is not null)
                _jump.Tag = CreateJumpUri(target);
        }
        if (_open is not null)
            _open.IsEnabled = target is not null;
    }

    private void Watch(IHierarchical item, bool attached)
    {
        if (attached)
            item.AttachedToHierarchy += OnHierarchyChanged;
        else
            item.DetachedFromHierarchy += OnHierarchyChanged;
        _watched.Add(item);
    }

    private void Unwatch()
    {
        _historyWatch?.Dispose();
        _historyWatch = null;
        foreach (IHierarchical item in _watched)
        {
            item.AttachedToHierarchy -= OnHierarchyChanged;
            item.DetachedFromHierarchy -= OnHierarchyChanged;
        }
        _watched.Clear();
    }

    // A removal or its undo can be part of a larger change, so the tool is made again once it has finished. The tab's view
    // model lets go of an effect that leaves the scene, so it cannot simply be pointed at the effect again.
    private void OnHierarchyChanged(object? sender, HierarchyAttachmentEventArgs e) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        if (_rebindPending) return;
        _rebindPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebindPending = false;
            if (this.IsAttachedToVisualTree())
                Build(FindOwner());
        }, DispatcherPriority.Background);
    }

    private void Release()
    {
        _releasing = true;
        try
        {
            if (_registered)
            {
                _registered = false;
                _owner?.EmbeddedToolSlots.SetEligible(this, false);
            }
            _selection?.Dispose();
            _selection = null;
            _heightInputs?.Dispose();
            _heightInputs = null;
            Unwatch();
            if (_context is not null)
            {
                var settings = new JsonObject();
                _context.WriteToJson(settings);
                _settings = JsonNode.Parse(settings.ToJsonString())!.AsObject();
                _context.IsSelected.Value = false;
            }
            _body.Children.Clear();
            if (_view is not null)
                _view.DataContext = null;
            (_view as IDisposable)?.Dispose();
            _context?.Dispose();
            DisposeSnapshot();
            _context = null;
            _view = null;
            _target = null;
            _live = false;
            Classes.Set("agent-tool-live", false);
            Classes.Set("agent-tool-paused", false);
        }
        finally
        {
            _releasing = false;
        }
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _viewport = e.EffectiveViewport;
        UpdateEligibility();
    }

    // A monitor may compute while it is attached, shown, and at least partly in sight.
    private void UpdateEligibility()
    {
        if (_tool is not { IsMonitor: true } || _owner is null || _context is null)
            return;

        var bounds = new Rect(Bounds.Size);
        bool eligible = this.IsAttachedToVisualTree() && IsEffectivelyVisible
            && bounds.Width > 0 && bounds.Height > 0 && _viewport.Intersects(bounds);
        if (eligible == _registered)
            return;
        _registered = eligible;
        _owner.EmbeddedToolSlots.SetEligible(this, eligible);
    }

    private void CaptureSnapshot()
    {
        if (_view is not { Bounds: { Width: >= 1, Height: >= 1 } bounds } view || !view.IsAttachedToVisualTree())
            return;

        try
        {
            double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(bounds.Width * scale), (int)Math.Ceiling(bounds.Height * scale)),
                new Vector(96 * scale, 96 * scale));
            try
            {
                bitmap.Render(view);
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
            DisposeSnapshot();
            _snapshot = bitmap;
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogDebug(ex, "Could not keep the last frame of a paused embedded tool.");
        }
    }

    private void DisposeSnapshot()
    {
        _snapshot?.Dispose();
        _snapshot = null;
    }

    private Control CreatePausedOverlay()
    {
        var panel = new Panel { Name = "ToolPaused" };
        if (_snapshot is not null)
        {
            panel.Children.Add(new Image
            {
                Name = "ToolLastFrame",
                Source = _snapshot,
                Stretch = Stretch.Fill,
                Opacity = 0.35,
                IsHitTestVisible = false
            });
        }

        var resume = new Button
        {
            Name = "ToolResumeButton",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = default,
            Content = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FluentIcon { Icon = Icon.Play, FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock
                    {
                        Text = AgentStrings.SurfaceToolPaused, FontSize = 12.5, FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            }
        };
        // Why it paused and how to resume it is the button's tooltip.
        AutomationProperties.SetName(resume, AgentStrings.SurfaceToolResume);
        ToolTip.SetTip(resume, AgentStrings.SurfaceToolResume);
        resume.Click += (_, _) => Resume();
        panel.Children.Add(resume);
        return panel;
    }

    private Control CreateHeader()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        header.Children.Add(new FluentIcon
        {
            Icon = _tool?.Icon ?? Icon.Wrench,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        });

        // Just the tool's name; what it edits is the name's tooltip.
        _caption = AgentCardChrome.SectionHeader(Title);
        _caption.Name = "ToolTitle";
        Grid.SetColumn(_caption, 1);
        header.Children.Add(_caption);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (_tool is { IsTargetBound: true })
        {
            ToggleButton follow = AgentCardChrome.IconToggle("ToolFollowSelectionButton", Icon.CursorClick,
                AgentStrings.SurfaceToolFollowSelection, AgentStrings.SurfaceToolFollowSelectionTip);
            follow.IsChecked = _follow;
            follow.IsCheckedChanged += (_, _) => SetFollowSelection(follow.IsChecked == true);
            buttons.Children.Add(follow);

            _jump = AgentCardChrome.IconButton("ToolJumpButton", Icon.ArrowForward, AgentStrings.SurfaceJump);
            _jump.IsVisible = false;
            _jump.Click += (_, _) =>
            {
                if (_jump.Tag is string uri)
                    _invokeAction(new AgentUiNavigateAction(AgentStrings.SurfaceJump, uri), _jump);
            };
            buttons.Children.Add(_jump);
        }

        _open = AgentCardChrome.IconButton("ToolOpenInTabButton", Icon.Open, AgentStrings.SurfaceToolOpenInTab);
        _open.IsEnabled = _tool is not null && _editor is not null;
        _open.Click += (_, _) => OpenInTab();
        buttons.Children.Add(_open);
        Grid.SetColumn(buttons, 2);
        header.Children.Add(buttons);
        return header;
    }

    private void SetCaption(string? caption)
    {
        if (_caption is null) return;
        ToolTip.SetTip(_caption, string.IsNullOrEmpty(caption) ? Title : $"{Title} · {caption}");
    }

    private void ShowNote(string label, string explanation)
    {
        if (_message is null) return;
        _message.Text = label;
        if (_message.Parent is Control note)
        {
            note.IsVisible = true;
            ToolTip.SetTip(note, explanation);
            AutomationProperties.SetHelpText(note, explanation);
        }
        if (_open is not null) _open.IsEnabled = false;
    }

    private void HideNote()
    {
        if (_message?.Parent is Control note) note.IsVisible = false;
    }

    // The element's name with the target's, as the timeline and the properties name them.
    private static string GetTargetName(CoreObject target)
    {
        string name = GetObjectName(target);
        return (target as IHierarchical)?.FindHierarchicalParent<Element>() is { } element
            ? $"{GetObjectName(element)} · {name}"
            : name;
    }

    private static string GetObjectName(CoreObject obj)
        => string.IsNullOrWhiteSpace(obj.Name.Value) ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : obj.Name.Value;

    // The target's own link: it selects and reveals the element holding it, as its Markdown link would.
    private string CreateJumpUri(CoreObject target)
    {
        string uri = $"beutl://object/{target.Id.Value:D}";
        var query = new List<string>();
        if ((target as IHierarchical)?.FindHierarchicalParent<Element>() is { } element)
            query.Add($"element={element.Id.Value:D}");
        if (Guid.TryParse(_node.Target?.SceneId, out Guid sceneId))
            query.Add($"scene={sceneId:D}");
        return query.Count == 0 ? uri : $"{uri}?{string.Join('&', query)}";
    }

    // Holds the tool's view at the height its tool asks for at the card's width, worked out again when the width changes.
    private sealed class ToolBody : Panel
    {
        private double _width = double.NaN;
        private double _height;

        // Measures the height again at the same width, after a setting that changes it.
        public void Remeasure()
        {
            _width = double.NaN;
            InvalidateMeasure();
        }

        public Func<double, double>? HeightForWidth
        {
            get;
            set
            {
                field = value;
                _width = double.NaN;
                InvalidateMeasure();
            }
        }

        protected override void ChildrenChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            base.ChildrenChanged(sender, e);
            _width = double.NaN;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 320;
            if (width != _width)
            {
                _width = width;
                _height = HeightForWidth?.Invoke(width) ?? 0;
            }
            foreach (Control child in Children)
                child.Measure(new Size(width, _height));
            return new Size(double.IsFinite(availableSize.Width) ? 0 : width, _height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (Control child in Children)
                child.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }
}
