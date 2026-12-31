using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Views;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views.Dock;
using Dock.Model.Controls;
using Dock.Model.Core;
using static Beutl.HeadlessUITests.AgentEditFollowerTests;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AutoHiddenToolTabTests
{
    private Fixture _fixture = null!;
    private DockHostViewModel Host => _fixture.Editor.DockHost;

    [SetUp]
    public async Task SetUp() => _fixture = await CreateFixtureAsync(follow: false);

    [TearDown]
    public void TearDown()
    {
        _fixture.Window.Close();
        HeadlessTestHelpers.Settle();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Selection_keeps_the_visible_tab_in_front(bool pinned)
    {
        _fixture.Editor.Player.OpenPreviewSettings.Execute();
        _fixture.Select(_fixture.Near);
        var properties = _fixture.PropertyTabs.Single();
        if (pinned)
        {
            properties.IsPinned.Value = true;
            _fixture.Select(_fixture.Far);
        }

        var right = _fixture.DockOf(DockAnchor.Right);
        Host.Factory.PinDockable(Host.FindDockable(properties)!);
        var front = right.ActiveDockable;
        _fixture.Select(pinned ? _fixture.Near : _fixture.Far);
        HeadlessTestHelpers.Render(3);
        Assert.That(properties.Element.Value, Is.SameAs(pinned ? _fixture.Near : _fixture.Far));
        Assert.That(right.ActiveDockable, Is.SameAs(front));
        Assert.That(Host.FindFrontTool(properties), Is.Null);
        Assert.That(Host.Layout.Value.PinnedDock?.ActiveDockable, Is.Null);
        if (pinned)
            Assert.That(front!.Context, Is.InstanceOf<ElementPropertyTabViewModel>().And.Not.SameAs(properties));
        else
        {
            var controls = _fixture.Window.GetVisualDescendants().Where(v => v.IsEffectivelyVisible);
            Assert.That(controls.OfType<PreviewSettingsTabView>(), Is.Not.Empty);
            Assert.That(controls.OfType<ElementPropertyTabView>(), Is.Empty);
        }
    }

    [AvaloniaTest]
    public void Object_selection_updates_the_auto_hidden_property_tab_in_place()
    {
        var properties = new ObjectPropertyTabViewModel(_fixture.Editor);
        var right = _fixture.DockOf(DockAnchor.Right);
        Assert.That(Host.OpenToolTab(properties, right), Is.True);
        Host.Factory.PinDockable(Host.FindDockable(properties)!);
        var front = right.ActiveDockable;

        _fixture.Select(_fixture.FarRect);

        Assert.That(properties.ChildContext.Value?.Target, Is.SameAs(_fixture.FarRect));
        Assert.That(right.ActiveDockable, Is.SameAs(front));
        Assert.That(Host.FindFrontTool(properties), Is.Null);
        Assert.That(Host.Layout.Value.PinnedDock?.ActiveDockable, Is.Null);
    }

    [AvaloniaTest]
    [TestCase("Scene")]
    [TestCase("Preview")]
    [TestCase("Layout")]
    public void Command_previews_the_existing_tool(string command)
    {
        var editor = _fixture.Editor;
        void Open()
        {
            switch (command)
            {
                case "Scene": ScenePanelHelper.Show(editor); break;
                case "Preview": editor.Player.OpenPreviewSettings.Execute(); break;
                case "Layout": TestShell.MainViewModel.MenuBar.OpenDockLayoutTab.Execute(); break;
            }
        }

        Open();
        IToolContext tool = command switch
        {
            "Scene" => _fixture.PropertyTabs.Single(),
            "Preview" => editor.FindToolTab<PreviewSettingsTabViewModel>()!,
            _ => Host.FindToolContext(typeof(DockLayoutTabExtension))!
        };
        var tab = Host.FindDockable(tool)!;
        var owner = (IToolDock)tab.Owner!;
        Host.Factory.PinDockable(tab);
        var front = owner.ActiveDockable;
        Open();
        Assert.That(owner.ActiveDockable, Is.SameAs(front));
        Assert.That(Host.Layout.Value.PinnedDock?.ActiveDockable, Is.SameAs(tab));
    }

    [AvaloniaTest]
    [TestCase(DockAnchor.Left, false)]
    [TestCase(DockAnchor.Left, true)]
    [TestCase(DockAnchor.Right, false)]
    [TestCase(DockAnchor.Right, true)]
    [TestCase(DockAnchor.Bottom, false)]
    [TestCase(DockAnchor.Bottom, true)]
    public void Activation_respects_the_former_dock(DockAnchor anchor, bool empty)
    {
        var owner = _fixture.DockOf(anchor);
        IToolContext tool = anchor == DockAnchor.Bottom ? _fixture.Timeline : new ElementPropertyTabViewModel(_fixture.Editor);
        Assert.That(Host.OpenToolTab(tool, owner), Is.True);
        var tab = Host.FindDockable(tool)!;
        if (empty)
        {
            foreach (var other in owner.VisibleDockables!.OfType<BeutlToolDockable>().Where(t => t != tab).ToArray())
                Host.CloseToolTab(other.ToolContext);
        }
        else if (owner.VisibleDockables!.Count == 1)
            Host.OpenToolTab(new ElementPropertyTabViewModel(_fixture.Editor), owner);

        Host.Factory.PinDockable(tab);
        var front = owner.ActiveDockable;
        Assert.That(front == null, Is.EqualTo(empty));
        var root = Host.Layout.Value;
        void Check(string trigger, bool preview)
        {
            Assert.That(owner.ActiveDockable, Is.SameAs(front), trigger);
            Assert.That(Host.FindFrontTool(tool), Is.Null, trigger);
            Assert.That(root.PinnedDock?.ActiveDockable, Is.SameAs(preview ? tab : null), trigger);
        }

        Assert.That(Host.OpenBehind(tool), Is.True);
        Check("Behind", false);
        tool.IsSelected.Value = true;
        Check("Selected", true);
        Host.Factory.HidePreviewingDockables(root);
        Assert.That(Host.OpenToolTab(tool), Is.True);
        Check("Open", true);
        Assert.That(Host.OpenToolTab(tool), Is.True);
        Check("Repeat", true);
        Host.Factory.HidePreviewingDockables(root);
        SwitchTo(tab);
        Check("Switcher", true);
    }

    [AvaloniaTest]
    public void New_tool_survives_dismissing_the_preview(
        [Values(DockAnchor.Left, DockAnchor.Right, DockAnchor.Bottom)] DockAnchor anchor,
        [Values] bool empty,
        [Values("Selection", "PreviewSettings", "ExplicitTarget", "Picker", "Switcher")] string trigger)
    {
        _fixture.Select(_fixture.Near);
        var properties = _fixture.PropertyTabs.Single();
        properties.IsPinned.Value = true;
        var tab = Host.FindDockable(properties)!;
        var owner = _fixture.DockOf(anchor);
        var right = _fixture.DockOf(DockAnchor.Right);
        if (owner != right)
            Host.Factory.MoveDockable(right, owner, tab, null);
        if (empty)
        {
            foreach (var other in owner.VisibleDockables!.OfType<BeutlToolDockable>().Where(t => t != tab).ToArray())
                Host.CloseToolTab(other.ToolContext);
        }
        else if (owner.VisibleDockables!.Count == 1)
        {
            var timeline = Host.FindDockable(_fixture.Timeline)!;
            Host.Factory.MoveDockable(_fixture.DockOf(DockAnchor.Bottom), owner, timeline, null);
        }

        Host.Factory.PinDockable(tab);
        Assert.That(owner.VisibleDockables!.Count == 0, Is.EqualTo(empty));
        Assert.That(Host.OpenToolTab(properties), Is.True);
        var root = Host.Layout.Value;
        var preview = root.PinnedDock;
        Assert.That(preview?.ActiveDockable, Is.SameAs(tab));
        Assert.That(root.FocusedDockable, Is.SameAs(tab));
        var before = Host.Factory.EnumerateTools().ToArray();

        switch (trigger)
        {
            case "Selection":
                _fixture.Select(_fixture.Far);
                break;
            case "PreviewSettings":
                _fixture.Editor.Player.OpenPreviewSettings.Execute();
                break;
            case "Picker":
                HeadlessTestHelpers.Render(3);
                var plus = _fixture.Window.GetVisualDescendants().OfType<ToolTabAddButton>()
                    .Single(button => button.DataContext == preview);
                plus.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                HeadlessTestHelpers.Render(3);
                var page = _fixture.Window.GetVisualDescendants().OfType<NewToolTabView>().Single();
                var picker = (NewToolTabDockable)page.DataContext!;
                picker.SearchText = HistoryTabExtension.Instance.Name;
                page.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                HeadlessTestHelpers.Render(3);
                break;
            case "ExplicitTarget":
                Assert.That(Host.OpenToolTab(new PreviewSettingsTabViewModel(_fixture.Editor), preview), Is.True);
                break;
            case "Switcher":
                var switcher = TestShell.MainViewModel.TabSwitcher;
                Assert.That(switcher.Begin(TabSwitcherGroup.NewTools, 1, KeyModifiers.None), Is.True);
                int index = switcher.NewTools.ToList().FindIndex(item => item.Extension == HistoryTabExtension.Instance);
                Assert.That(index, Is.GreaterThanOrEqualTo(0));
                switcher.Select(TabSwitcherGroup.NewTools, index);
                Assert.That(switcher.Commit(), Is.Not.Null);
                break;
        }

        var added = Host.Factory.EnumerateTools().Except(before).SingleOrDefault();
        Assert.That(added, Is.Not.Null);
        if (trigger == "Picker")
            Assert.That(added!.ToolContext.Extension, Is.SameAs(HistoryTabExtension.Instance));
        Assert.That(added!.Owner, Is.Not.SameAs(preview));
        Host.Factory.HidePreviewingDockables(root);
        Assert.That(added.Owner, Is.SameAs(owner));
        Assert.That(owner.VisibleDockables, Does.Contain(added));
        Assert.That(Host.Factory.EnumerateTools(), Does.Contain(added));
    }

    [AvaloniaTest]
    public void Reload_does_not_reserve_a_place_in_the_preview()
    {
        var properties = _fixture.PropertyTabs.Single();
        var tab = Host.FindDockable(properties)!;
        var owner = tab.Owner;
        Host.Factory.PinDockable(tab);
        Assert.That(Host.OpenToolTab(properties), Is.True);
        var held = Host.HoldToolTabs(type => type == properties.Extension.GetType());
        Assert.That(held.Single().Dock, Is.SameAs(owner));
        Assert.That(held.Single().Place, Is.Null);
        Assert.That(Host.RestoreToolTabs(held), Is.Empty);
        Host.Factory.HidePreviewingDockables(Host.Layout.Value);
        Assert.That(Host.FindDockable(_fixture.PropertyTabs.Single())!.Owner, Is.SameAs(owner));
    }

    [AvaloniaTest]
    public void TryPreviewPinnedTool_handles_detached_unpinned_and_pinned_tabs()
    {
        using var detached = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor);
        Assert.That(Host.Factory.TryPreviewPinnedTool(detached), Is.False);

        var tab = Host.FindDockable(_fixture.PropertyTabs.Single())!;
        Assert.That(Host.Factory.TryPreviewPinnedTool(tab), Is.False);

        Host.Factory.PinDockable(tab);
        Assert.That(Host.Factory.TryPreviewPinnedTool(tab), Is.True);
        Assert.That(Host.Layout.Value.PinnedDock?.ActiveDockable, Is.SameAs(tab));

        Assert.That(Host.Factory.TryPreviewPinnedTool(tab), Is.True);
        Assert.That(Host.Layout.Value.PinnedDock?.ActiveDockable, Is.SameAs(tab));
    }

    [AvaloniaTest]
    public void FindToolDock_handles_null_unpinned_pinned_and_orphaned_docks()
    {
        Assert.That(Host.Factory.FindToolDock(null), Is.Null);

        var right = _fixture.DockOf(DockAnchor.Right);
        var tab = Host.FindDockable(_fixture.PropertyTabs.Single())!;
        Assert.That(Host.Factory.FindToolDock(tab), Is.SameAs(right));

        Host.Factory.PinDockable(tab);
        Assert.That(Host.Factory.FindToolDock(tab), Is.SameAs(right));

        Assert.That(Host.Factory.TryPreviewPinnedTool(tab), Is.True);
        Assert.That(Host.Factory.FindToolDock(tab), Is.SameAs(right));

        var uninitializedFactory = new BeutlDockFactory(_fixture.Editor);
        Assert.That(uninitializedFactory.FindToolDock(tab), Is.Null);

        var tempDock = Host.Factory.CreateToolDock();
        tempDock.Alignment = Alignment.Right;
        tempDock.VisibleDockables = Host.Factory.CreateList<IDockable>();
        Host.Factory.AddDockable((IDock)right.Owner!, tempDock);

        var extra = new ElementPropertyTabViewModel(_fixture.Editor);
        Assert.That(Host.OpenToolTab(extra, tempDock), Is.True);
        var extraTab = Host.FindDockable(extra)!;
        Host.Factory.PinDockable(extraTab);
        Assert.That(Host.Factory.TryPreviewPinnedTool(extraTab), Is.True);
        if (BeutlDockFactory.Traverse(Host.Layout.Value).Contains(tempDock))
            Host.Factory.RemoveDockable(tempDock, collapse: false);

        Assert.That(BeutlDockFactory.Traverse(Host.Layout.Value), Does.Not.Contain(tempDock));
        Assert.That(Host.Factory.FindToolDock(extraTab), Is.Null);

        extraTab.OriginalOwner = null;
        extraTab.Owner = Host.Layout.Value;
        Assert.That(Host.Factory.FindToolDock(extraTab), Is.Null);
    }

    [AvaloniaTest]
    public void ReleaseForReload_handles_visible_and_unlisted_tabs()
    {
        var right = _fixture.DockOf(DockAnchor.Right);
        var visibleTab = Host.FindDockable(_fixture.PropertyTabs.Single())!;
        var place = Host.Factory.ReleaseForReload(visibleTab);
        Assert.That(place, Is.Not.Null);
        Assert.That(right.VisibleDockables, Does.Contain(place));

        var detached = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor);
        Assert.That(Host.Factory.ReleaseForReload(detached), Is.Null);

        var dockWithoutList = Host.Factory.CreateToolDock();
        dockWithoutList.VisibleDockables = null;
        var noListTab = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor)
        {
            Owner = dockWithoutList,
        };
        Assert.That(Host.Factory.ReleaseForReload(noListTab), Is.Null);

        var unlistedTab = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor)
        {
            Owner = right,
        };
        Assert.That(Host.Factory.ReleaseForReload(unlistedTab), Is.Null);
    }

    [AvaloniaTest]
    public void Host_queries_and_OpenBehind_handle_unopened_hidden_visible_and_empty_docks()
    {
        using var unopened = new ElementPropertyTabViewModel(_fixture.Editor);
        Assert.That(Host.IsAutoHidden(unopened), Is.False);
        Assert.That(Host.FindFrontTool(unopened), Is.Null);

        var right = _fixture.DockOf(DockAnchor.Right);
        var visible = _fixture.PropertyTabs.Single();
        Assert.That(Host.IsAutoHidden(visible), Is.False);
        Assert.That(Host.FindFrontTool(visible), Is.SameAs(visible));

        var root = Host.Layout.Value;
        root.HiddenDockables ??= Host.Factory.CreateList<IDockable>();
        using (var ownerless = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor))
        {
            root.HiddenDockables.Add(ownerless);
            try
            {
                Assert.That(Host.FindFrontTool(ownerless.ToolContext), Is.Null);
            }
            finally
            {
                root.HiddenDockables.Remove(ownerless);
            }
        }

        var dockWithoutList = Host.Factory.CreateToolDock();
        dockWithoutList.VisibleDockables = null;
        using (var noListTab = new BeutlToolDockable(new ElementPropertyTabViewModel(_fixture.Editor), _fixture.Editor)
        {
            Owner = dockWithoutList,
        })
        {
            root.HiddenDockables.Add(noListTab);
            try
            {
                Assert.That(Host.FindFrontTool(noListTab.ToolContext), Is.Null);
            }
            finally
            {
                root.HiddenDockables.Remove(noListTab);
            }
        }

        foreach (var other in right.VisibleDockables!.OfType<BeutlToolDockable>().ToArray())
            Host.CloseToolTab(other.ToolContext);
        Assert.That(right.ActiveDockable, Is.Null);

        var inactive = new ElementPropertyTabViewModel(_fixture.Editor);
        Assert.That(Host.OpenToolTab(inactive, right, activate: false), Is.True);
        right.ActiveDockable = null;
        Assert.That(Host.FindFrontTool(inactive), Is.Null);
        Assert.That(Host.OpenToolTab(inactive, target: null, activate: false), Is.True);
        Assert.That(right.ActiveDockable, Is.Null);

        Assert.That(Host.OpenBehind(inactive), Is.True);
        Assert.That(right.ActiveDockable?.Context, Is.SameAs(inactive));

        var second = new ElementPropertyTabViewModel(_fixture.Editor);
        Assert.That(Host.OpenBehind(second), Is.True);
        Assert.That(right.ActiveDockable?.Context, Is.SameAs(inactive));
    }

    [AvaloniaTest]
    public void Property_tab_activation_and_disposal_follow_front_tab_and_layout_state()
    {
        var right = _fixture.DockOf(DockAnchor.Right);
        _fixture.Editor.Player.OpenPreviewSettings.Execute();
        Assert.That(right.ActiveDockable?.Context, Is.InstanceOf<PreviewSettingsTabViewModel>());

        _fixture.Editor.SelectWithoutCoveringTools(_fixture.Near);
        Assert.That(right.ActiveDockable?.Context, Is.InstanceOf<PreviewSettingsTabViewModel>());

        foreach (var tool in Host.Factory.EnumerateTools().ToArray())
            Host.CloseToolTab(tool.ToolContext);

        var emptyRoot = Host.Factory.CreateRootDock();
        emptyRoot.VisibleDockables = Host.Factory.CreateList<IDockable>();
        Host.Factory.SetRootDock(emptyRoot);
        Host.Layout.Value = emptyRoot;

        _fixture.Select(_fixture.Far);
        Assert.That(Host.Factory.EnumerateTools(), Is.Empty);
    }

    [AvaloniaTest]
    public void TabSwitcher_falls_back_to_first_tool_dock_when_no_tool_is_focused()
    {
        Host.Factory.SetFocusedDockable(Host.Layout.Value, null);
        var focused = Host.Factory.CurrentDockable ?? Host.Layout.Value.FocusedDockable;
        Assert.That(Host.Factory.FindToolDock(focused), Is.Null);

        var firstDock = Host.Factory.FindFirstToolDock();
        Assert.That(firstDock, Is.Not.Null);

        var switcher = TestShell.MainViewModel.TabSwitcher;
        Assert.That(switcher.Begin(TabSwitcherGroup.NewTools, 1, KeyModifiers.None), Is.True);
        int index = switcher.NewTools.ToList().FindIndex(item => item.Extension == HistoryTabExtension.Instance);
        Assert.That(index, Is.GreaterThanOrEqualTo(0));
        switcher.Select(TabSwitcherGroup.NewTools, index);
        Assert.That(switcher.Commit(), Is.Not.Null);

        var added = Host.Factory.EnumerateTools()
            .Single(tool => tool.ToolContext.Extension == HistoryTabExtension.Instance);
        Assert.That(added.Owner, Is.SameAs(firstDock));
    }

    private static void SwitchTo(BeutlToolDockable tab)
    {
        var switcher = TestShell.MainViewModel.TabSwitcher;
        Assert.That(switcher.Begin(TabSwitcherGroup.Tools, 1, KeyModifiers.Control), Is.True);
        int index = switcher.Tools.ToList().FindIndex(item => item.Tool == tab);
        Assert.That(index, Is.GreaterThanOrEqualTo(0));
        switcher.Select(TabSwitcherGroup.Tools, index);
        switcher.Commit();
    }
}
