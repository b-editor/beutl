using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Inpc;
using Dock.Model.Inpc.Controls;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;

namespace Beutl.ViewModels.Dock;

internal enum OtherProjectPart
{
    Agents,
    Preview,
    Timeline,
}

// A tab of a project that is on another computer. It stays where it is.
internal sealed class OtherProjectDockable : Tool
{
    public OtherProjectDockable(OtherProjectViewModel model, OtherProjectPart part, string title, Icon icon)
    {
        Id = part.ToString();
        Title = title;
        Icon = new FluentIconSource { Icon = icon };
        Context = Model = model;
        Part = part;
        CanClose = CanPin = CanFloat = CanDrag = CanDrop = CanDockAsDocument = false;
    }

    public OtherProjectViewModel Model { get; }

    public OtherProjectPart Part { get; }

    /// <summary>Gets the icon the tab strip shows left of the title.</summary>
    public FAIconSource Icon { get; }
}

// How a project on another computer is laid out: the agents on the left, and the picture above the timeline beside them.
internal sealed class OtherProjectDock : Factory
{
    private const double AgentShare = 0.4;
    private const double PreviewShare = 0.6;

    public OtherProjectDock(OtherProjectViewModel model)
    {
        IProportionalDock right = CreateProportionalDock();
        right.Orientation = Orientation.Vertical;
        right.Proportion = 1 - AgentShare;
        right.VisibleDockables = CreateList<IDockable>(
            CreatePane(new OtherProjectDockable(model, OtherProjectPart.Preview, Strings.Preview, FluentIcons.Common.Icon.Play), PreviewShare),
            CreateProportionalDockSplitter(),
            CreatePane(new OtherProjectDockable(model, OtherProjectPart.Timeline, Strings.Timeline, FluentIcons.Common.Icon.GlanceHorizontal), 1 - PreviewShare));

        IProportionalDock all = CreateProportionalDock();
        all.Orientation = Orientation.Horizontal;
        all.IsCollapsable = false;
        all.VisibleDockables = CreateList<IDockable>(
            CreatePane(new OtherProjectDockable(model, OtherProjectPart.Agents, AgentStrings.Title, FluentIcons.Common.Icon.Bot), AgentShare),
            CreateProportionalDockSplitter(),
            right);

        Layout = CreateRootDock();
        Layout.IsCollapsable = false;
        Layout.VisibleDockables = CreateList<IDockable>(all);
        Layout.ActiveDockable = Layout.DefaultDockable = all;
        InitLayout(Layout);
    }

    public IRootDock Layout { get; }

    private IToolDock CreatePane(OtherProjectDockable tab, double proportion)
    {
        IToolDock pane = CreateToolDock();
        pane.Proportion = proportion;
        pane.GripMode = GripMode.Hidden;
        pane.IsCollapsable = false;
        pane.VisibleDockables = CreateList<IDockable>(tab);
        pane.ActiveDockable = tab;
        return pane;
    }
}
