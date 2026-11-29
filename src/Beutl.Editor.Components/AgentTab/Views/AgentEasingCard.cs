using System.ComponentModel.DataAnnotations;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// The easing node: an easing curve, and while its target keyframe can be edited in this tab's scene, the Object Property
// tab's easing editor for that keyframe, with a jump to the keyframe and the Graph Editor. The editor exists only while the
// card is in the visual tree; each time it is shown the card finds the keyframe again by id, and draws the curve the agent
// gave, read-only, when it cannot.
internal sealed class AgentEasingCard : Border
{
    private const double SnapshotHeight = 120;

    private readonly AgentUiEasingNode _node;
    private readonly Action<AgentUiAction, Control> _invokeAction;
    private readonly StackPanel _content = new() { Spacing = 6 };
    private readonly List<IHierarchical> _watched = [];
    // What the target last resolved to, so that undoing the removal of the keyframe or its object brings the editor back.
    private IHierarchical[] _lastKnown = [];
    // The keyframe the card edits once it has found it, so that removing a keyframe before it does not move the card on to
    // another one. It lives only as long as the card; a card shown again for a reopened thread finds it by the target.
    private KeyFrame? _pinned;
    private AgentLiveKeyFrameEasing? _live;
    // Watches the scene history while the target's object is missing and was never seen, so restoring it brings the
    // editor back.
    private IDisposable? _historyWatch;
    private bool _rebindPending;

    public AgentEasingCard(AgentUiEasingNode node, Action<AgentUiAction, Control> invokeAction)
    {
        _node = node;
        _invokeAction = invokeAction;
        Padding = new Thickness(8, 6);
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        this.Bind(BackgroundProperty, this.GetResourceObservable("ControlAltFillColorSecondaryBrush"));
        this.Bind(BorderBrushProperty, this.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        Child = _content;
        Build(owner: null);
    }

    internal AgentLiveKeyFrameEasing? Live => _live;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Build(FindOwner());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Release();
        _content.Children.Clear();
    }

    // The curve the node describes. A preset is the easing class of that name, which the schema checks.
    internal static Easing CreateSnapshot(AgentUiEasingNode node)
    {
        if (node.Spline is [var x1, var y1, var x2, var y2])
            return new SplineEasing((float)x1, (float)y1, (float)x2, (float)y2);

        return FindPresetType(node.Preset) is { } type && Activator.CreateInstance(type) is Easing easing
            ? easing
            : new LinearEasing();
    }

    internal static Type? FindPresetType(string? preset)
        => AgentUiEasingPresets.IsKnown(preset)
            && typeof(Easing).Assembly.GetType($"{typeof(Easing).Namespace}.{preset}") is { } type
            && type.IsAssignableTo(typeof(Easing)) && !type.IsAbstract
                ? type
                : null;

    private AgentTabViewModel? FindOwner()
        => this.GetVisualAncestors().OfType<Control>().Select(control => control.DataContext)
            .OfType<AgentTabViewModel>().FirstOrDefault();

    private void Build(AgentTabViewModel? owner)
    {
        Release();
        _content.Children.Clear();
        _live = _node.Target is { } target ? owner?.CreateLiveKeyFrameEasing(target, _pinned) : null;
        if (_live is { } live)
        {
            _pinned = live.KeyFrame;
            _lastKnown = live.Object is IHierarchical obj ? [obj, live.KeyFrame] : [live.KeyFrame];
            foreach (IHierarchical item in _lastKnown)
                Watch(item, attached: false);
            BuildLive(live);
        }
        else
        {
            foreach (IHierarchical item in _lastKnown)
                Watch(item, attached: true);
            // A target never seen here, whether its object or only its keyframe is missing, is retried after each history
            // change; the card is a snapshot then, so a rebuild only happens once the keyframe can be edited again.
            if (_lastKnown.Length == 0 && _node.Target is { } missing && owner?.SceneHistoryChanged is { } historyChanged)
            {
                _historyWatch = historyChanged.Subscribe(_ => Dispatcher.UIThread.Post(() =>
                {
                    if (this.IsAttachedToVisualTree() && FindOwner() is { } now && now.CanResolveEasingTarget(missing))
                        ScheduleRebuild();
                }, DispatcherPriority.Background));
            }
            BuildSnapshot();
        }

        Classes.Set("agent-easing-live", _live is not null);
        Classes.Set("agent-easing-snapshot", _live is null);
    }

    private void Watch(IHierarchical item, bool attached)
    {
        if (attached)
            item.AttachedToHierarchy += OnHierarchyChanged;
        else
            item.DetachedFromHierarchy += OnHierarchyChanged;
        _watched.Add(item);
    }

    private void Release()
    {
        _historyWatch?.Dispose();
        _historyWatch = null;
        foreach (IHierarchical item in _watched)
        {
            item.AttachedToHierarchy -= OnHierarchyChanged;
            item.DetachedFromHierarchy -= OnHierarchyChanged;
        }
        _watched.Clear();
        _live?.Dispose();
        _live = null;
    }

    // A removal or its undo can be part of a larger change, so the card is built again once it has finished.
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

    private void BuildLive(AgentLiveKeyFrameEasing live)
    {
        string title = _node.Label ?? $"{GetObjectName(live.Object)} · {GetPropertyName(live.Property)}";
        MediaTime sceneStart = (live.Object as IHierarchical)?.FindHierarchicalParent<Scene>()?.Start.Value ?? MediaTime.Zero;
        string keyFrame = string.Format(
            CultureInfo.CurrentCulture, AgentStrings.SurfaceEasingKeyFrameAt, (live.SceneTime - sceneStart).ToSeconds());
        _content.Children.Add(CreateHeader(title, keyFrame));

        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        Button jump = BuiltInAgentUiNodeRenderer.CreateActionButton(
            new AgentUiNavigateAction(AgentStrings.SurfaceJump, CreateJumpUri(_node.Target!, live)), _invokeAction, compact: true);
        jump.Name = "EasingJumpButton";
        ToolTip.SetTip(jump, keyFrame);
        actions.Children.Add(jump);

        var graphEditor = new Button
        {
            Name = "EasingGraphEditorButton",
            Padding = new Thickness(8, 3),
            MinHeight = 26,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FluentIcon { Icon = Icon.Open, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock
                    {
                        Text = AgentStrings.SurfaceEasingOpenGraphEditor, FontSize = 12, VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        AutomationProperties.SetName(graphEditor, AgentStrings.SurfaceEasingOpenGraphEditor);
        graphEditor.Click += (_, _) =>
        {
            if (_live is { } current)
                FindOwner()?.OpenGraphEditor(current);
        };
        actions.Children.Add(graphEditor);
        _content.Children.Add(actions);

        foreach (IPropertyEditorContext context in live.Editor.Editors)
        {
            if (PropertyEditorContextToViewConverter.HideMenu.Convert(context, typeof(Control), null, CultureInfo.CurrentCulture)
                is Control control)
            {
                _content.Children.Add(new ContentControl { DataContext = context, Content = control });
            }
        }

        AutomationProperties.SetName(this, title);
    }

    private void BuildSnapshot()
    {
        Easing snapshot = CreateSnapshot(_node);
        string curve = DescribeCurve(_node);
        string title = _node.Label ?? _node.Target?.PropertyName ?? curve;
        _content.Children.Add(CreateHeader(title, ReferenceEquals(title, curve) ? null : curve));
        _content.Children.Add(new EasingCurveEditor
        {
            Name = "EasingSnapshot",
            Easing = snapshot,
            IsReadOnly = true,
            Height = SnapshotHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch
        });

        if (_node.Target is not null)
        {
            var note = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
            note.Children.Add(new FluentIcon
            {
                Icon = Icon.PlugDisconnected,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0)
            });
            var text = new TextBlock
            {
                Name = "EasingNotLiveNote",
                Text = AgentStrings.SurfaceEasingNotLive,
                Classes = { "agent-caption" },
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(text, 1);
            note.Children.Add(text);
            _content.Children.Add(note);
        }

        AutomationProperties.SetName(this, title);
    }

    private static Control CreateHeader(string title, string? caption)
    {
        var header = new StackPanel { Spacing = 1 };
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (caption is not null)
        {
            header.Children.Add(new TextBlock { Text = caption, Classes = { "agent-caption" }, TextWrapping = TextWrapping.Wrap });
        }
        return header;
    }

    // The preset's display name, or the spline's with its control points.
    internal static string DescribeCurve(AgentUiEasingNode node)
    {
        if (node.Spline is [var x1, var y1, var x2, var y2])
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.##}, {2:0.##}, {3:0.##}, {4:0.##})",
                TypeDisplayHelpers.GetLocalizedName(typeof(SplineEasing)), x1, y1, x2, y2);
        }

        return FindPresetType(node.Preset) is { } type ? TypeDisplayHelpers.GetLocalizedName(type) : node.Preset ?? string.Empty;
    }

    private static string GetObjectName(CoreObject obj)
        => string.IsNullOrWhiteSpace(obj.Name.Value) ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : obj.Name.Value;

    private static string GetPropertyName(IProperty property)
        => property.GetAttributes()?.OfType<DisplayAttribute>().FirstOrDefault()?.GetName() ?? property.Name;

    // The keyframe's own link: it seeks to the keyframe and selects and reveals its element, as its Markdown link would.
    internal static string CreateJumpUri(AgentUiEasingTarget target, AgentLiveKeyFrameEasing live)
    {
        string uri = $"beutl://object/{live.KeyFrame.Id.Value:D}";
        var query = new List<string>();
        if (live.Element is { } element)
            query.Add($"element={element.Id.Value:D}");
        if (Guid.TryParse(target.SceneId, out Guid sceneId))
            query.Add($"scene={sceneId:D}");
        return query.Count == 0 ? uri : $"{uri}?{string.Join('&', query)}";
    }
}
