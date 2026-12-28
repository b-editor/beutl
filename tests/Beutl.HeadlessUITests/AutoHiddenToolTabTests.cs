using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Views;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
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
