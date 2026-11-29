using System.ComponentModel.DataAnnotations;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.AgentTab.Views;

// The propertyEditor node: Beutl's own editors for a few properties of live objects, grouped by object with one jump for
// each. The editors exist only while the card is in the visual tree. Each time it is shown it finds the objects again by
// id, and an object it cannot find, such as a deleted one or one in a scene this tab does not edit, shows a read-only note
// instead.
internal sealed class AgentPropertyEditorCard : Border
{
    private readonly AgentUiPropertyEditorNode _node;
    private readonly Action<AgentUiAction, Control> _invokeAction;
    private readonly StackPanel _rows = new() { Spacing = AgentCardChrome.SectionGap };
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
        var resolved = new (AgentUiPropertyTarget Target, AgentLivePropertyEditor? Editor, bool ObjectFound)[_node.Targets.Count];
        for (int i = 0; i < _node.Targets.Count; i++)
        {
            AgentUiPropertyTarget target = _node.Targets[i];
            AgentLivePropertyEditor? editor = owner?.CreateLivePropertyEditor(target);
            if (editor is null)
            {
                bool found = owner?.CanResolveLiveTarget(target) == true;
                if (_lastKnown[i] is { } removed)
                    Watch(removed, attached: true);
                // An object that is there but has no editable property of that name stays unavailable; retrying it would
                // rebuild the live rows on every edit.
                else if (!found)
                    unwatched.Add(target);
                resolved[i] = (target, null, found);
                continue;
            }

            _editors.Add(editor);
            if (editor.Object is IHierarchical hierarchical)
            {
                _lastKnown[i] = hierarchical;
                Watch(hierarchical, attached: false);
            }
            resolved[i] = (target, editor, true);
        }

        foreach (Control group in Group(resolved, owner).Select(CreateGroup))
        {
            if (_rows.Children.Count > 0)
                _rows.Children.Add(AgentCardChrome.Divider());
            _rows.Children.Add(group);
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

    // One group per object, in the order the targets first name them. A live object's targets share its group, and so does
    // a target the object has no such property for; the targets of an object that is not here share one unavailable group
    // per object and scene.
    private List<TargetGroup> Group(
        (AgentUiPropertyTarget Target, AgentLivePropertyEditor? Editor, bool ObjectFound)[] resolved, AgentTabViewModel? owner)
    {
        Guid? currentScene = owner?.EmbeddedToolEditor?.GetService<Scene>()?.Id.Value;
        var groups = new List<TargetGroup>();
        for (int i = 0; i < resolved.Length; i++)
        {
            (AgentUiPropertyTarget target, AgentLivePropertyEditor? editor, bool found) = resolved[i];
            TargetGroup? group;
            if (editor is not null)
            {
                group = groups.FirstOrDefault(candidate => ReferenceEquals(candidate.Key, editor.Object));
                if (group is null)
                {
                    group = new TargetGroup(editor.Object, editor.Object, IsLive: true);
                    groups.Add(group);
                }
            }
            else
            {
                Guid? id = Guid.TryParse(target.ObjectId, out Guid parsed) ? parsed : null;
                group = null;
                if (found && id is { } objectId)
                {
                    group = groups.FirstOrDefault(candidate => candidate.IsLive && candidate.Object?.Id.Value == objectId);
                    if (group is null && resolved.FirstOrDefault(item => item.Editor?.Object.Id.Value == objectId).Editor is { } later)
                        group = AddGroup(groups, new TargetGroup(later.Object, later.Object, IsLive: true));
                }
                if (group is null)
                {
                    Guid? scene = Guid.TryParse(target.SceneId, out Guid sceneId) && sceneId != currentScene ? sceneId : null;
                    var key = (Id: id?.ToString("D") ?? target.ObjectId, Scene: scene);
                    group = groups.FirstOrDefault(candidate => !candidate.IsLive && Equals(candidate.Key, key))
                        ?? AddGroup(groups, new TargetGroup(key, _lastKnown[i] as CoreObject, IsLive: false));
                }
            }

            group.Items.Add((target, editor));
        }
        return groups;

        static TargetGroup AddGroup(List<TargetGroup> groups, TargetGroup group)
        {
            groups.Add(group);
            return group;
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

    private Control CreateGroup(TargetGroup group)
        => group.IsLive ? CreateLiveGroup(group) : CreateUnavailableGroup(group);

    // One line naming the object, with one jump for it, then the editors, whose own labels name the properties. A group of
    // one labeled target goes by the agent's label; the object's and its element's names are the header's tooltip.
    private Control CreateLiveGroup(TargetGroup group)
    {
        CoreObject obj = group.Object!;
        (AgentUiPropertyTarget firstTarget, AgentLivePropertyEditor? first) = group.Items.First(item => item.Editor is not null);
        string objectName = GetObjectName(obj);
        string where = first!.Element is { } owner && !ReferenceEquals(owner, obj) ? $"{objectName} · {GetObjectName(owner)}" : objectName;
        string title = group.Items is [{ Target.Label: { } onlyLabel }] ? onlyLabel : objectName;

        Button jump = AgentCardChrome.IconButton("PropertyJumpButton", Icon.ArrowForward, AgentStrings.SurfaceJump);
        jump.Click += (_, _) => _invokeAction(new AgentUiNavigateAction(AgentStrings.SurfaceJump, CreateJumpUri(firstTarget, first)), jump);

        var content = new StackPanel { Spacing = AgentCardChrome.SectionSpacing };
        content.Children.Add(AgentCardChrome.HeaderRow(AgentCardChrome.SectionHeader(title, where), jump));
        foreach ((AgentUiPropertyTarget target, AgentLivePropertyEditor? editor) in group.Items)
        {
            if (editor is null)
            {
                content.Children.Add(CreateMissingRow(target));
                continue;
            }

            foreach (IPropertyEditorContext context in editor.Editors)
            {
                if (PropertyEditorContextToViewConverter.Instance.Convert(context, typeof(Control), null, CultureInfo.CurrentCulture)
                    is Control control)
                {
                    AgentCardChrome.FitEditor(control);
                    var row = new ContentControl { DataContext = context, Content = control };
                    // The editor names its property; a label the agent gave that says something else is the row's tooltip.
                    if (target.Label is { } label && !NamesProperty(label, editor.Property))
                        ToolTip.SetTip(row, label);
                    content.Children.Add(row);
                }
            }
        }

        var root = new Border { Child = content, Classes = { "agent-property-live" } };
        AutomationProperties.SetName(root, title);
        return root;
    }

    // A target whose object is here but has no editable property of that name.
    private static Control CreateMissingRow(AgentUiPropertyTarget target)
    {
        string title = target.Label ?? target.PropertyName;
        var row = new Grid
        {
            Name = "PropertyMissing",
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
            Classes = { "agent-property-missing" }
        };
        row.Children.Add(AgentCardChrome.Line(title, className: "agent-caption"));
        Control note = AgentCardChrome.Note("PropertyMissingNote", Icon.PlugDisconnected, AgentStrings.SurfaceNotFound,
            AgentStrings.SurfacePropertyUnavailable);
        Grid.SetColumn(note, 1);
        row.Children.Add(note);
        AutomationProperties.SetName(row, title);
        return row;
    }

    // One line for an object that cannot be edited here; the properties the agent asked for are its tooltip.
    private static Control CreateUnavailableGroup(TargetGroup group)
    {
        string properties = string.Join(", ", group.Items.Select(item => item.Target.Label ?? item.Target.PropertyName).Distinct());
        string title = group.Object is { } known ? GetObjectName(known) : properties;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(AgentCardChrome.SectionHeader(title, ReferenceEquals(title, properties) ? null : $"{title} · {properties}"));
        Control note = AgentCardChrome.Note("PropertyUnavailableNote", Icon.PlugDisconnected, AgentStrings.SurfaceNotFound,
            AgentStrings.SurfacePropertyUnavailable);
        Grid.SetColumn(note, 1);
        row.Children.Add(note);

        var root = new Border { Child = row, Classes = { "agent-property-unavailable" } };
        AutomationProperties.SetName(root, title);
        return root;
    }

    private static bool NamesProperty(string label, IProperty property)
        => string.Equals(label, property.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(label, property.GetAttributes()?.OfType<DisplayAttribute>().FirstOrDefault()?.GetName(),
                StringComparison.CurrentCultureIgnoreCase);

    private static string GetObjectName(CoreObject obj)
        => string.IsNullOrWhiteSpace(obj.Name.Value) ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : obj.Name.Value;

    // Key is the live object, or the id and scene of an object that is not here; Object is what names the group, when known.
    private sealed record TargetGroup(object Key, CoreObject? Object, bool IsLive)
    {
        public List<(AgentUiPropertyTarget Target, AgentLivePropertyEditor? Editor)> Items { get; } = [];
    }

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
