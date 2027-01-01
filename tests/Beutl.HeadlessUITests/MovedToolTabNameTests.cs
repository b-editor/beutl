using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.AutoSplitTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Components.TransitionTab;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

// The tool tabs moved out of the app keep the layouts and pins saved under the name the app wrote for them.
[TestFixture]
public sealed class MovedToolTabNameTests
{
    private static readonly (ToolTabExtension Extension, string FormerName)[] s_moved =
    [
        (TransitionTabExtension.Instance, "[Beutl].Services.PrimitiveImpls:TransitionTabExtension"),
        (MissingMediaTabExtension.Instance, "[Beutl].Services.PrimitiveImpls:MissingMediaTabExtension"),
        (VersionControlTabExtension.Instance, "[Beutl].Services.PrimitiveImpls:VersionControlTabExtension"),
        (DockLayoutTabExtension.Instance, "[Beutl].Services.PrimitiveImpls:DockLayoutTabExtension"),
        (HistoryTabExtension.Instance, "[Beutl].Services.PrimitiveImpls:HistoryTabExtension"),
    ];

    [AvaloniaTest]
    public async Task A_layout_and_a_pin_saved_under_the_former_name_find_the_tab()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("moved-tool-tab");
        JsonObject layout = editor.DockHost.CaptureLayout();
        JsonArray tools = FirstToolList(layout)!;
        foreach ((_, string formerName) in s_moved)
        {
            tools.Add(new JsonObject
            {
                ["$type"] = "tool",
                ["extension"] = new JsonObject { ["$type"] = formerName }
            });
        }

        Assert.That(editor.DockHost.ApplyLayout(layout), Is.True);
        ToolTabExtension[] opened = [.. editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext.Extension)];
        Assert.Multiple(() =>
        {
            foreach ((ToolTabExtension extension, string formerName) in s_moved)
            {
                Assert.That(opened, Does.Contain(extension), formerName);
                Assert.That(NewToolTabDockable.IndexOfPin([formerName], extension), Is.Zero, formerName);
            }
        });

    }

    // As the scene settings, which became a part of the property tab.
    [AvaloniaTest]
    public async Task A_tool_that_is_gone_is_left_out_of_a_layout_and_the_one_in_front_stays_in_front()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("gone-tool-tab");
        JsonObject layout = editor.DockHost.CaptureLayout();
        JsonArray tools = FirstToolList(layout)!;
        tools.Clear();
        tools.Add(Tool("[Beutl.Editor.Components].HistoryTab:HistoryTabExtension"));
        tools.Add(Tool("[Beutl.Editor.Components].SceneSettingsTab:SceneSettingsTabExtension"));
        tools.Add(Tool("[Beutl.Editor.Components].DockLayoutTab:DockLayoutTabExtension"));
        tools.Add(Tool("[Beutl.Editor.Components].VersionControlTab:VersionControlTabExtension"));
        tools.Parent!["activeDockableIndex"] = 2;

        Assert.That(editor.DockHost.ApplyLayout(layout), Is.True);
        BeutlToolDockable history = editor.DockHost.Factory.EnumerateTools().Single(tool => tool.ToolContext.Extension is HistoryTabExtension);
        var dock = (IDock)history.Owner!;
        Assert.Multiple(() =>
        {
            Assert.That(dock.VisibleDockables, Has.Count.EqualTo(3));
            Assert.That((dock.ActiveDockable as BeutlToolDockable)?.ToolContext.Extension, Is.InstanceOf<DockLayoutTabExtension>());
        });

        static JsonObject Tool(string name) => new() { ["$type"] = "tool", ["extension"] = new JsonObject { ["$type"] = name } };
    }

    [AvaloniaTest]
    public async Task Two_tabs_that_became_one_open_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("merged-tool-tab");
        JsonObject layout = editor.DockHost.CaptureLayout();
        JsonArray tools = FirstToolList(layout)!;
        foreach (string name in new[] { "SilenceSplitTab:SilenceSplitTabExtension", "CutDetectionTab:CutDetectionTabExtension" })
        {
            tools.Add(new JsonObject
            {
                ["$type"] = "tool",
                ["extension"] = new JsonObject { ["$type"] = $"[Beutl.Editor.Components].{name}" }
            });
        }

        Assert.That(editor.DockHost.ApplyLayout(layout), Is.True);
        Assert.That(editor.DockHost.Factory.EnumerateTools().Count(tool => tool.ToolContext.Extension is AutoSplitTabExtension), Is.EqualTo(1));
    }

    private static JsonArray? FirstToolList(JsonNode? node) => node switch
    {
        JsonObject obj when obj["tools"] is JsonArray found => found,
        JsonObject obj => obj.Select(pair => FirstToolList(pair.Value)).FirstOrDefault(found => found is not null),
        JsonArray array => array.Select(FirstToolList).FirstOrDefault(found => found is not null),
        _ => null
    };
}
