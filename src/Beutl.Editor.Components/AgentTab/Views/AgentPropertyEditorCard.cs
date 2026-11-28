using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// The propertyEditor node: Beutl's own editors for a few properties of live objects. The editors exist only while the card
// is in the visual tree. Each time it is shown it finds the objects again by id, and a target it cannot find, such as a
// deleted object or one in a scene this tab does not edit, shows a read-only row instead.
internal sealed class AgentPropertyEditorCard : Border
{
    private readonly AgentUiPropertyEditorNode _node;
    private readonly Action<AgentUiAction, Control> _invokeAction;
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly List<AgentLivePropertyEditor> _editors = [];
    private readonly List<IHierarchical> _watched = [];
    // The object each target last resolved to, so that undoing its removal brings the editor back.
    private readonly IHierarchical?[] _lastKnown;
    // Watches the scene history while a target has no object to watch, so restoring that object brings its editor back.
    private IDisposable? _historyWatch;
    private bool _rebindPending;

    public AgentPropertyEditorCard(AgentUiPropertyEditorNode node, Action<AgentUiAction, Control> invokeAction)
    {
        _node = node;
        _invokeAction = invokeAction;
        _lastKnown = new IHierarchical?[node.Targets.Count];
        Child = _rows;
        BuildRows(owner: null);
    }

    internal IReadOnlyList<AgentLivePropertyEditor> LiveEditors => _editors;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BuildRows(FindOwner());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Release();
        Array.Clear(_lastKnown);
        _rows.Children.Clear();
    }

    private AgentTabViewModel? FindOwner()
        => this.GetVisualAncestors().OfType<Control>().Select(control => control.DataContext)
            .OfType<AgentTabViewModel>().FirstOrDefault();

    private void BuildRows(AgentTabViewModel? owner)
    {
        Release();
        _rows.Children.Clear();
        var unwatched = new List<AgentUiPropertyTarget>();
        for (int i = 0; i < _node.Targets.Count; i++)
        {
            AgentUiPropertyTarget target = _node.Targets[i];
            AgentLivePropertyEditor? editor = owner?.CreateLivePropertyEditor(target);
            if (editor is null)
            {
                if (_lastKnown[i] is { } removed)
                    Watch(removed, attached: true);
                // An object that is there but has no editable property of that name stays unavailable; retrying it would
                // rebuild the live rows on every edit.
                else if (owner?.CanResolveLiveTarget(target) != true)
                    unwatched.Add(target);
                _rows.Children.Add(CreateUnavailableRow(target));
                continue;
            }

            _editors.Add(editor);
            if (editor.Object is IHierarchical hierarchical)
            {
                _lastKnown[i] = hierarchical;
                Watch(hierarchical, attached: false);
            }
            _rows.Children.Add(CreateLiveRow(target, editor));
        }

        // Rebuilding on every history change would recreate the live editors while they are being dragged, so the rows are
        // rebuilt only once one of these targets can be found again.
        if (unwatched.Count > 0 && owner?.SceneHistoryChanged is { } historyChanged)
        {
            _historyWatch = historyChanged.Subscribe(_ => Dispatcher.UIThread.Post(() =>
            {
                if (this.IsAttachedToVisualTree() && FindOwner() is { } current && unwatched.Any(current.CanResolveLiveTarget))
                    ScheduleRebuild();
            }, DispatcherPriority.Background));
        }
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
        foreach (AgentLivePropertyEditor editor in _editors)
            editor.Dispose();
        _editors.Clear();
    }

    // A removal or its undo can be part of a larger change, so the rows are built again once it has finished.
    private void OnHierarchyChanged(object? sender, HierarchyAttachmentEventArgs e) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        if (_rebindPending) return;
        _rebindPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebindPending = false;
            if (this.IsAttachedToVisualTree())
                BuildRows(FindOwner());
        }, DispatcherPriority.Background);
    }

    private Control CreateLiveRow(AgentUiPropertyTarget target, AgentLivePropertyEditor editor)
    {
        var content = new StackPanel { Spacing = 2 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        string title = target.Label ?? GetObjectName(editor.Object);
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var jump = BuiltInAgentUiNodeRenderer.CreateActionButton(
            new AgentUiNavigateAction(AgentStrings.SurfaceJump, CreateJumpUri(target, editor)), _invokeAction, compact: true);
        jump.Name = "PropertyJumpButton";
        jump.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(jump, title);
        Grid.SetColumn(jump, 1);
        header.Children.Add(jump);
        content.Children.Add(header);

        foreach (IPropertyEditorContext context in editor.Editors)
        {
            if (PropertyEditorContextToViewConverter.Instance.Convert(context, typeof(Control), null, CultureInfo.CurrentCulture)
                is Control control)
            {
                content.Children.Add(new ContentControl { DataContext = context, Content = control });
            }
        }

        Border row = CreateRow(content);
        row.Classes.Add("agent-property-live");
        AutomationProperties.SetName(row, title);
        return row;
    }

    private static Control CreateUnavailableRow(AgentUiPropertyTarget target)
    {
        string title = target.Label ?? target.PropertyName;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        grid.Children.Add(new FluentIcon
        {
            Icon = Icon.PlugDisconnected,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0)
        });

        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = title, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
        if (target.Label is not null)
        {
            text.Children.Add(new TextBlock { Text = target.PropertyName, Classes = { "agent-caption" }, TextWrapping = TextWrapping.Wrap });
        }
        text.Children.Add(new TextBlock
        {
            Text = AgentStrings.SurfacePropertyUnavailable,
            Classes = { "agent-caption" },
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        Border row = CreateRow(grid);
        row.Classes.Add("agent-property-unavailable");
        AutomationProperties.SetName(row, title);
        return row;
    }

    private static Border CreateRow(Control child)
    {
        var row = new Border
        {
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = child
        };
        row.Bind(BackgroundProperty, row.GetResourceObservable("ControlAltFillColorSecondaryBrush"));
        row.Bind(BorderBrushProperty, row.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        return row;
    }

    private static string GetObjectName(CoreObject obj)
        => string.IsNullOrWhiteSpace(obj.Name.Value) ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : obj.Name.Value;

    // The same link the property's Markdown link would be, so the jump selects and reveals it as that does.
    internal static string CreateJumpUri(AgentUiPropertyTarget target, AgentLivePropertyEditor editor)
    {
        string uri = $"beutl://object/{editor.Object.Id.Value:D}?property={Uri.EscapeDataString(editor.Property.Name)}";
        if (editor.Element is { } element)
            uri += $"&element={element.Id.Value:D}";
        if (Guid.TryParse(target.SceneId, out Guid sceneId))
            uri += $"&scene={sceneId:D}";
        return uri;
    }
}
