using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentTabGenerativeUiTests
{
    [AvaloniaTest]
    public async Task Present_ui_mcp_tool_validates_and_returns_surface_envelope()
    {
        string directory = CreateDirectory("agent-ui-tool-");
        try
        {
            await using AgentHostEndpoint host = CreateHost(TestShell.Editor, directory, "ui-token");
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            var tools = await client.ListToolsAsync();
            Assert.That(tools.Select(tool => tool.Name), Does.Contain(AgentHostUiTools.PresentUiToolName));

            using JsonDocument bodyDoc = JsonDocument.Parse(
                """
                {
                    "kind": "stack",
                    "spacing": 6,
                    "children": [
                        { "kind": "text", "text": "Adjusted exposure and contrast.", "tone": "default" },
                        { "kind": "metrics", "items": [{ "label": "Exposure", "value": "+0.4 EV" }] }
                    ]
                }
                """
            );
            using JsonDocument actionsDoc = JsonDocument.Parse(
                """
                [
                    { "type": "navigate", "label": "Jump to 2s", "uri": "beutl://time/2", "primary": true },
                    { "type": "sendPrompt", "label": "Apply to all clips", "prompt": "Apply this color look to all clips." }
                ]
                """
            );

            CallToolResult validCall = await client.CallToolAsync(
                AgentHostUiTools.PresentUiToolName,
                new Dictionary<string, object?>
                {
                    ["title"] = "Color adjustment summary",
                    ["subtitle"] = "Scene 1",
                    ["badge"] = "Applied",
                    ["body"] = bodyDoc.RootElement,
                    ["actions"] = actionsDoc.RootElement,
                }
            );
            JsonObject payload = Success(validCall);
            Assert.That(payload["uiVersion"]!.GetValue<int>(), Is.EqualTo(AgentUiSurfaceLimits.CurrentSchemaVersion));

            string rawJson = ((TextContentBlock)validCall.Content[0]).Text;
            Assert.That(
                AgentUiSurfaceCodec.TryParseFromToolOutput(rawJson, out AgentUiSurface? parsed, out _),
                Is.True
            );
            Assert.Multiple(() =>
            {
                Assert.That(parsed!.Title, Is.EqualTo("Color adjustment summary"));
                Assert.That(parsed.Badge, Is.EqualTo("Applied"));
                Assert.That(parsed.Actions, Has.Count.EqualTo(2));
            });

            using JsonDocument unsafeActionsDoc = JsonDocument.Parse(
                """
                [
                    { "type": "navigate", "label": "Bad link", "uri": "https://example.com" }
                ]
                """
            );
            CallToolResult invalidCall = await client.CallToolAsync(
                AgentHostUiTools.PresentUiToolName,
                new Dictionary<string, object?>
                {
                    ["title"] = "Invalid",
                    ["body"] = bodyDoc.RootElement,
                    ["actions"] = unsafeActionsDoc.RootElement,
                }
            );
            AssertError(invalidCall, "validation_rejected");
            JsonObject error = Payload(invalidCall)["error"]!.AsObject();
            Assert.That(error["message"]!.GetValue<string>(), Does.Contain("beutl://"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Present_ui_accepts_property_editor_cards_and_rejects_too_many_targets()
    {
        string directory = CreateDirectory("agent-ui-property-tool-");
        try
        {
            await using AgentHostEndpoint host = CreateHost(TestShell.Editor, directory, "ui-token");
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            static JsonElement Body(int count)
            {
                var targets = Enumerable
                    .Range(0, count)
                    .Select(_ => new
                    {
                        objectId = Guid.NewGuid().ToString("D"),
                        propertyName = "Opacity",
                        label = "Glow",
                    });
                return JsonSerializer.SerializeToElement(new { kind = "propertyEditor", targets });
            }

            CallToolResult valid = await client.CallToolAsync(
                AgentHostUiTools.PresentUiToolName,
                new Dictionary<string, object?>
                {
                    ["title"] = "Fine-tune",
                    ["body"] = Body(AgentUiSurfaceLimits.MaxPropertyEditorTargets),
                }
            );
            string rawJson = ((TextContentBlock)valid.Content[0]).Text;
            Assert.That(
                AgentUiSurfaceCodec.TryParseFromToolOutput(rawJson, out AgentUiSurface? parsed, out _),
                Is.True
            );
            Assert.That(
                ((AgentUiPropertyEditorNode)parsed!.Body).Targets,
                Has.Count.EqualTo(AgentUiSurfaceLimits.MaxPropertyEditorTargets)
            );

            CallToolResult tooMany = await client.CallToolAsync(
                AgentHostUiTools.PresentUiToolName,
                new Dictionary<string, object?>
                {
                    ["title"] = "Fine-tune",
                    ["body"] = Body(AgentUiSurfaceLimits.MaxPropertyEditorTargets + 1),
                }
            );
            AssertError(tooMany, "validation_rejected");
            Assert.That(Payload(tooMany)["error"]!["message"]!.GetValue<string>(), Does.Contain("targets"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Present_ui_promotes_to_top_level_and_implicit_tool_adapters_render_rich_cards_and_actions()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var openedLinks = new List<AgentMarkdownLink>();
        workspace.OpenMarkdownLink = (link, _) =>
        {
            openedLinks.Add(link);
            return Task.FromResult(true);
        };

        var surface = new AgentUiSurface(
            SurfaceId: "review-card",
            Title: "Edit summary",
            Subtitle: "Checked 2 clips",
            Badge: "OK",
            Body: new AgentUiStackNode([
                new AgentUiTextNode("Applied fade-in to the opening title."),
                new AgentUiMetricListNode([new AgentUiMetricItem("Clips", "2")]),
                new AgentUiCalloutNode("No clipping detected.", AgentUiSeverity.Success),
            ]),
            Actions:
            [
                new AgentUiNavigateAction("Go to 3s", "beutl://time/3", Primary: true),
                new AgentUiPromptAction("Polish shadows", "Warm up the shadows slightly."),
            ]
        );

        string presentUiEnvelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new { uiVersion = 1, surface = AgentUiSurfaceCodec.ToJsonElement(surface) },
            }
        );

        Guid subtitleId = Guid.NewGuid();
        string listSubtitlesEnvelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    cues = new[]
                    {
                        new
                        {
                            elementId = subtitleId.ToString("D"),
                            layer = 1,
                            startSeconds = 1.5,
                            endSeconds = 4.0,
                            text = "Welcome to Beutl",
                        },
                    },
                },
            }
        );

        string findGapsEnvelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    gaps = new[]
                    {
                        new
                        {
                            layer = 0,
                            startSeconds = 4.0,
                            endSeconds = 5.25,
                        },
                    },
                },
            }
        );

        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            if (request.Text == "Analyze scene")
            {
                workspace.Bridge.Emit(
                    new AgentToolCallStarted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t1",
                        "mcp__beutl__list_subtitles",
                        "beutl"
                    )
                );
                workspace.Bridge.Emit(
                    new AgentToolCallCompleted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t1",
                        AgentToolStatus.Completed,
                        [new AgentToolOutput("text", listSubtitlesEnvelope)]
                    )
                );

                workspace.Bridge.Emit(
                    new AgentToolCallStarted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t2",
                        "mcp__beutl__find_gaps",
                        "beutl"
                    )
                );
                workspace.Bridge.Emit(
                    new AgentToolCallCompleted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t2",
                        AgentToolStatus.Completed,
                        [new AgentToolOutput("text", findGapsEnvelope)]
                    )
                );

                workspace.Bridge.Emit(
                    new AgentToolCallStarted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t3",
                        "mcp__beutl__present_ui",
                        "beutl"
                    )
                );
                workspace.Bridge.Emit(
                    new AgentToolCallCompleted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        "t3",
                        AgentToolStatus.Completed,
                        [new AgentToolOutput("text", presentUiEnvelope)]
                    )
                );

                workspace.Bridge.Emit(
                    new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Here is the summary.")
                );
            }
            return Task.CompletedTask;
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Analyze scene";
        await vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !vm.IsRunning && vm.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );

        // Promoted present_ui card stays visible at top level even after the turn completes and folds work items.
        Assert.Multiple(() =>
        {
            Assert.That(
                vm.DisplayTimeline.OfType<AgentSurfaceItem>().Select(item => item.Surface.Title),
                Is.EqualTo(new[] { "Edit summary" })
            );

            var work = vm.DisplayTimeline.OfType<AgentTurnWorkItem>().Single();
            var tools = work.Entries.OfType<AgentToolItem>().ToArray();
            var subtitlesTool = tools.Single(tool => tool.ToolName == "list_subtitles");
            var gapsTool = tools.Single(tool => tool.ToolName == "find_gaps");
            Assert.That(subtitlesTool.HasRichSurface, Is.True);
            Assert.That(subtitlesTool.CanGroup, Is.False);
            Assert.That(gapsTool.HasRichSurface, Is.True);
            Assert.That(gapsTool.CanGroup, Is.False);
        });

        // Render in a narrow dock window and verify both declarative and implicit surfaces render & invoke actions.
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = vm };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 760);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);

            var surfaceViews = view.GetVisualDescendants()
                .OfType<AgentSurfaceView>()
                .Where(control => control.IsEffectivelyVisible)
                .ToArray();
            Assert.That(surfaceViews, Has.Length.GreaterThanOrEqualTo(1));
            Assert.That(surfaceViews.Any(control => control.Surface?.Title == "Edit summary"), Is.True);
            HeadlessCapture.SaveIfRequested(view, string.Empty, "generative-ui-promoted");

            var work = vm.DisplayTimeline.OfType<AgentTurnWorkItem>().Single();
            work.IsExpanded = true;
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(view, string.Empty, "generative-ui-tool-cards");
            work.IsExpanded = false;
            HeadlessTestHelpers.Render(2);

            var navigateButton = surfaceViews
                .SelectMany(control => control.GetVisualDescendants().OfType<Button>())
                .Single(button => AutomationProperties.GetName(button) == "Go to 3s");
            navigateButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(2);

            Assert.That(openedLinks, Has.Count.EqualTo(1));
            Assert.That(openedLinks[0].Kind, Is.EqualTo(AgentMarkdownLinkKind.Time));
            Assert.That(openedLinks[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));

            var promptButton = surfaceViews
                .SelectMany(control => control.GetVisualDescendants().OfType<Button>())
                .Single(button => AutomationProperties.GetName(button) == "Polish shadows");
            promptButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !vm.IsRunning
                && vm.Timeline.OfType<AgentUserItem>()
                    .Any(item => item.Text == "Polish shadows" || item.Text == "Warm up the shadows slightly.")
            );
            Assert.That(
                vm.Timeline.OfType<AgentUserItem>().Any(item => item.Text == "Warm up the shadows slightly."),
                Is.True
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // Persisted JSONL reload restores both the promoted surface and implicit tool rich surfaces.
        var thread = vm.SelectedThread!;
        var entries = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, thread.Id);
        var restored = new AgentThreadTimeline();
        restored.Restore(entries);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Items.OfType<AgentSurfaceItem>().Single().Surface.Title, Is.EqualTo("Edit summary"));
            Assert.That(
                restored.Items.OfType<AgentToolItem>().Single(t => t.ToolName == "list_subtitles").HasRichSurface,
                Is.True
            );
            Assert.That(
                restored.Items.OfType<AgentToolItem>().Single(t => t.ToolName == "find_gaps").HasRichSurface,
                Is.True
            );
        });
    }

    [AvaloniaTest]
    public void Present_ui_inside_a_subagent_keeps_its_card_inline()
    {
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var surface = new AgentUiSurface("nested", "Nested summary", new AgentUiTextNode("From a subagent."));
        string envelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new { uiVersion = 1, surface = AgentUiSurfaceCodec.ToJsonElement(surface) },
            }
        );

        var timeline = new AgentThreadTimeline();
        timeline.Restore([
            new AgentToolCallStarted(threadId, turnId, now, "task", "Task"),
            new AgentToolCallStarted(
                threadId,
                turnId,
                now,
                "child",
                "mcp__beutl__present_ui",
                "beutl",
                ParentToolCallId: "task"
            ),
            new AgentToolCallCompleted(
                threadId,
                turnId,
                now,
                "child",
                AgentToolStatus.Completed,
                [new AgentToolOutput("text", envelope)],
                ParentToolCallId: "task"
            ),
        ]);

        AgentToolItem parent = timeline.Items.OfType<AgentToolItem>().Single(tool => tool.ToolName == "Task");
        AgentToolItem child = parent.Children.OfType<AgentToolItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(timeline.Items.OfType<AgentSurfaceItem>(), Is.Empty);
            Assert.That(child.RichSurface?.Title, Is.EqualTo("Nested summary"));
        });
    }

    [AvaloniaTest]
    public void Tool_card_jumps_use_scene_relative_times()
    {
        string subtitles = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    cues = new[]
                    {
                        new
                        {
                            elementId = Guid.NewGuid().ToString("D"),
                            layer = 0,
                            startSeconds = 12.0,
                            endSeconds = 13.0,
                            text = "Cue",
                        },
                    },
                    sceneStartSeconds = 10.0,
                },
            }
        );
        string gaps = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    gaps = new[]
                    {
                        new
                        {
                            layer = 0,
                            startSeconds = 12.0,
                            endSeconds = 13.0,
                        },
                    },
                    sceneStartSeconds = 10.0,
                },
            }
        );

        static string JumpUri(AgentUiSurface? surface) =>
            Flatten(surface!.Body).OfType<AgentUiActionListNode>().Single().Items.Single().Action
                is AgentUiNavigateAction navigate
                ? navigate.Uri
                : throw new AssertionException("No navigate action.");

        static IEnumerable<AgentUiNode> Flatten(AgentUiNode node) =>
            node is AgentUiStackNode stack ? stack.Children.SelectMany(Flatten).Prepend(node) : [node];

        var subtitleMatch = AgentToolSurfaces.TryAdapt("list_subtitles", "beutl", subtitles);
        var gapMatch = AgentToolSurfaces.TryAdapt("find_gaps", "beutl", gaps);
        Assert.Multiple(() =>
        {
            Assert.That(JumpUri(subtitleMatch?.Surface), Does.EndWith("?time=2"));
            Assert.That(JumpUri(gapMatch?.Surface), Is.EqualTo("beutl://time/2"));
        });
    }

    private static IEnumerable<AgentUiNode> FlattenNodes(AgentUiNode node) =>
        node is AgentUiStackNode stack ? stack.Children.SelectMany(FlattenNodes).Prepend(node) : [node];

    private static string SingleJumpUri(AgentUiSurface? surface) =>
        FlattenNodes(surface!.Body).OfType<AgentUiActionListNode>().Single().Items.Single().Action
            is AgentUiNavigateAction navigate
            ? navigate.Uri
            : throw new AssertionException("No navigate action.");

    [AvaloniaTest]
    public async Task Restores_a_checked_in_uiVersion_1_thread_with_its_promoted_and_inline_cards()
    {
        // Written by AgentThreadStore.AppendAsync with schema version 1: a find_gaps call from before sceneStartSeconds
        // existed, then a present_ui call. Keep the file as it is; it stands for threads saved by earlier builds.
        string fixture = Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "Fixtures",
            "AgentThreads",
            "generative-ui-v1.jsonl"
        );
        string home = CreateDirectory("agent-ui-fixture-");
        try
        {
            string project = Path.Combine(home, "project.beutl");
            var store = new AgentThreadStore(home);
            var thread = await store.CreateAsync(project, "claude", "Timeline review", AgentPermissionMode.Auto);
            string threadDirectory = Path.GetDirectoryName(
                Directory
                    .GetFiles(Path.Combine(home, "agent-threads"), "index.json", SearchOption.AllDirectories)
                    .Single()
            )!;
            File.Copy(fixture, Path.Combine(threadDirectory, $"{thread.Id:N}.jsonl"));

            var entries = await store.ReadTimelineAsync(project, thread.Id);
            var timeline = new AgentThreadTimeline();
            timeline.Restore(entries);

            AgentSurfaceItem promoted = timeline.Items.OfType<AgentSurfaceItem>().Single();
            AgentToolItem presentUi = timeline
                .Items.OfType<AgentToolItem>()
                .Single(tool => tool.ToolName == "present_ui");
            AgentToolItem findGaps = timeline
                .Items.OfType<AgentToolItem>()
                .Single(tool => tool.ToolName == "find_gaps");
            Assert.Multiple(() =>
            {
                Assert.That(entries, Has.Count.EqualTo(7));
                Assert.That(promoted.ToolCallId, Is.EqualTo("toolu_present_ui"));
                Assert.That(promoted.Surface.SurfaceId, Is.EqualTo("timeline-review"));
                Assert.That(promoted.Surface.Title, Is.EqualTo("Timeline review"));
                Assert.That(promoted.Surface.Version, Is.EqualTo(AgentUiSurfaceLimits.CurrentSchemaVersion));
                Assert.That(
                    ((AgentUiStackNode)promoted.Surface.Body).Children.Select(node => node.GetType()),
                    Is.EqualTo(
                        new[] { typeof(AgentUiTextNode), typeof(AgentUiMetricListNode), typeof(AgentUiCalloutNode) }
                    )
                );
                Assert.That(
                    promoted.Surface.Actions!.Select(action => action.GetType()),
                    Is.EqualTo(new[] { typeof(AgentUiNavigateAction), typeof(AgentUiPromptAction) })
                );
                Assert.That(presentUi.HasRichSurface, Is.False);

                Assert.That(findGaps.RichSurface?.SurfaceId, Is.EqualTo("tool-find-gaps"));
                // No sceneStartSeconds in the old output: links fall back to timeline seconds.
                Assert.That(SingleJumpUri(findGaps.RichSurface), Is.EqualTo("beutl://time/4"));
            });
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    // present_ui cards are not validated again after the codec, so the placeholder must pass validation on its own.
    [AvaloniaTest]
    public void The_placeholder_for_an_unreadable_card_is_a_valid_surface() =>
        Assert.That(AgentUiSurfaceValidator.Validate(AgentToolSurfaces.CreateUnavailableSurface()), Is.Empty);

    [AvaloniaTest]
    public void Unreadable_present_ui_surfaces_render_a_placeholder_card()
    {
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        static string Envelope(int uiVersion, JsonObject surface) =>
            new JsonObject
            {
                ["isSuccess"] = true,
                ["value"] = new JsonObject { ["uiVersion"] = uiVersion, ["surface"] = surface },
            }.ToJsonString();

        string newer = Envelope(
            99,
            new JsonObject
            {
                ["surfaceId"] = "from-the-future",
                ["title"] = "Future card",
                ["body"] = new JsonObject { ["kind"] = "text", ["text"] = "Hello" },
                ["layout"] = "grid",
                ["version"] = 99,
            }
        );
        string unknownKind = Envelope(
            AgentUiSurfaceLimits.CurrentSchemaVersion,
            new JsonObject
            {
                ["surfaceId"] = "hologram",
                ["title"] = "Hologram card",
                ["body"] = new JsonObject { ["kind"] = "hologram", ["depth"] = 3 },
                ["version"] = AgentUiSurfaceLimits.CurrentSchemaVersion,
            }
        );
        string plain = """{"isSuccess":true,"value":{"note":"Nothing to show."}}""";

        AgentTimelineEvent[] Call(string id, string output, AgentToolStatus status = AgentToolStatus.Completed) =>
            [
                new AgentToolCallStarted(threadId, turnId, now, id, "mcp__beutl__present_ui", "beutl"),
                new AgentToolCallCompleted(threadId, turnId, now, id, status, [new AgentToolOutput("text", output)]),
            ];

        var timeline = new AgentThreadTimeline();
        timeline.Restore([
            .. Call("newer", newer),
            .. Call("unknown-kind", unknownKind),
            .. Call("plain", plain),
            .. Call("failed", newer, AgentToolStatus.Failed),
        ]);

        AgentSurfaceItem[] cards = timeline.Items.OfType<AgentSurfaceItem>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(cards.Select(card => card.ToolCallId), Is.EqualTo(new[] { "newer", "unknown-kind" }));
            Assert.That(
                cards.Select(card => card.Surface.SurfaceId),
                Is.All.EqualTo(AgentToolSurfaces.UnavailableSurfaceId)
            );
            Assert.That(
                cards.Select(card => card.Surface.Body),
                Has.All.Matches<AgentUiNode>(body => body is AgentUiCalloutNode { Severity: AgentUiSeverity.Info })
            );
            Assert.That(cards.Select(card => card.Surface.Actions), Has.All.Null);
            Assert.That(timeline.Items.OfType<AgentToolItem>().Select(tool => tool.HasRichSurface), Has.All.False);
        });
    }

    [AvaloniaTest]
    public void Tool_cards_from_outputs_without_scene_start_use_timeline_seconds()
    {
        string subtitles = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    cues = new[]
                    {
                        new
                        {
                            elementId = Guid.NewGuid().ToString("D"),
                            layer = 0,
                            startSeconds = 12.0,
                            endSeconds = 13.0,
                            text = "Cue",
                        },
                    },
                },
            }
        );
        string gaps = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    gaps = new[]
                    {
                        new
                        {
                            layer = 0,
                            startSeconds = 12.0,
                            endSeconds = 13.0,
                        },
                    },
                },
            }
        );

        var subtitleMatch = AgentToolSurfaces.TryAdapt("list_subtitles", "beutl", subtitles);
        var gapMatch = AgentToolSurfaces.TryAdapt("find_gaps", "beutl", gaps);
        Assert.Multiple(() =>
        {
            Assert.That(subtitleMatch?.Surface.SurfaceId, Is.EqualTo("tool-list-subtitles"));
            Assert.That(SingleJumpUri(subtitleMatch?.Surface), Does.EndWith("?time=12"));
            Assert.That(gapMatch?.Surface.SurfaceId, Is.EqualTo("tool-find-gaps"));
            Assert.That(SingleJumpUri(gapMatch?.Surface), Is.EqualTo("beutl://time/12"));
        });
    }
}
