using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

// A time an agent writes is a number of seconds, as a JSON number or as text ("8", "0.5"), or a TimeSpan string
// ("00:00:08"). A bare number used to read as days, or as flicks from JSON, wherever the TimeSpan parsers got it.
public sealed class AgentTimeInputTests
{
    // --- Tool parameters: create_project and add_scene ---

    [TestCase("8", "00:00:08")]
    [TestCase("0.5", "00:00:00.5000000")]
    [TestCase("1.25", "00:00:01.2500000")]
    [TestCase("00:00:08", "00:00:08")]
    [TestCase("00:00:01.500", "00:00:01.5000000")]
    // hh:mm, as TimeSpan reads it.
    [TestCase("0:08", "00:08:00")]
    public async Task Create_project_reads_the_duration_as_seconds_or_as_a_time_span(string duration, string expected)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"),
            width: 320,
            height: 180,
            frameRate: 30,
            duration: duration
        );

        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);
        Assert.That(created.Value!.Summary.Scenes.Single().Duration, Is.EqualTo(expected));
    }

    [TestCase("8s")]
    [TestCase("abc")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("1e400")]
    [TestCase("1e20")]
    [TestCase("")]
    public async Task Create_project_names_both_forms_for_a_duration_that_is_neither(string duration)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> result = await tools.CreateProject(
            Path.Combine(root, "time.bep"),
            width: 320,
            height: 180,
            frameRate: 30,
            duration: duration
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("duration"));
            // The accepted forms: seconds, and a TimeSpan string.
            Assert.That(result.Error.Message, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    [TestCase("0")]
    [TestCase("-3")]
    [TestCase("-0.5")]
    public async Task Create_project_still_requires_a_positive_duration_of_bare_seconds(string duration)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> result = await tools.CreateProject(
            Path.Combine(root, "time.bep"),
            width: 320,
            height: 180,
            frameRate: 30,
            duration: duration
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("duration"));
        });
    }

    [TestCase("2", "3.5", "00:00:02", "00:00:03.5000000")]
    [TestCase("0", "10", "00:00:00", "00:00:10")]
    [TestCase("00:00:02", "00:00:03", "00:00:02", "00:00:03")]
    public async Task Add_scene_reads_the_start_and_the_duration_as_seconds_or_as_a_time_span(
        string start,
        string duration,
        string expectedStart,
        string expectedDuration
    )
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());
        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"),
            width: 320,
            height: 180,
            frameRate: 30,
            duration: "10"
        );
        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);

        ToolResult<AddSceneResponse> added = await tools.AddScene(
            created.Value!.Session,
            width: 320,
            height: 180,
            start: start,
            duration: duration,
            name: "second"
        );

        Assert.That(added.IsSuccess, Is.True, added.Error?.Message);
        SceneSummary scene = added.Value!.Summary.Scenes.Single(item => item.Name == "second");
        Assert.Multiple(() =>
        {
            Assert.That(scene.Start, Is.EqualTo(expectedStart));
            Assert.That(scene.Duration, Is.EqualTo(expectedDuration));
        });
    }

    [TestCase("start", "8s")]
    [TestCase("duration", "abc")]
    public async Task Add_scene_names_both_forms_for_a_time_that_is_neither(string field, string text)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());
        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"),
            width: 320,
            height: 180,
            frameRate: 30,
            duration: "10"
        );
        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);

        ToolResult<AddSceneResponse> added = await tools.AddScene(
            created.Value!.Session,
            width: 320,
            height: 180,
            start: field == "start" ? text : "0",
            duration: field == "duration" ? text : "2"
        );

        Assert.Multiple(() =>
        {
            Assert.That(added.IsSuccess, Is.False);
            Assert.That(added.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(added.Error.Target, Is.EqualTo(field));
            Assert.That(added.Error.Message, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    // The parameters carry a description that names the form, so an agent need not guess it.
    [Test]
    public async Task The_tool_schema_names_the_time_form_on_each_time_parameter()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();

        var described = new List<string>();
        foreach (
            (string tool, string parameter) in new[]
            {
                ("create_project", "duration"),
                ("add_scene", "start"),
                ("add_scene", "duration"),
            }
        )
        {
            JsonElement property = tools
                .Single(item => item.Name == tool)
                .JsonSchema.GetProperty("properties")
                .GetProperty(parameter);
            string description = property.TryGetProperty("description", out JsonElement text)
                ? text.GetString() ?? string.Empty
                : string.Empty;
            if (
                !description.Contains("seconds", StringComparison.Ordinal)
                || !description.Contains("00:00:08", StringComparison.Ordinal)
                || !description.Contains("0:08", StringComparison.Ordinal)
            )
            {
                described.Add($"{tool}.{parameter}: {description}");
            }
        }

        Assert.That(described, Is.Empty, "Parameters whose description does not name the accepted time forms.");
    }

    // The Issue's three steps, over the MCP binding of the stdio host.
    [Test]
    public async Task A_stdio_session_reads_bare_numbers_as_seconds_in_every_place_the_issue_names()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;

        // 1. An 8-second project from "8".
        CallToolResult first = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "eight.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "8",
            }
        );
        ToolResult<CreateProjectResponse> firstResult = ToolResultReader.Read<CreateProjectResponse>(first);
        Assert.That(firstResult.IsSuccess, Is.True, firstResult.Error?.Message);
        Assert.That(firstResult.Value!.Summary.Scenes.Single().Duration, Is.EqualTo("00:00:08"));

        // 2. An Element at 2 s lasting 1 s, in a 10-second scene.
        CallToolResult second = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "ten.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "00:00:10",
            }
        );
        Assert.That(ToolResultReader.Read<CreateProjectResponse>(second).IsSuccess, Is.True);
        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    [nameof(Element.Start)] = "2",
                    [nameof(Element.Length)] = "1",
                    [nameof(Element.Objects)] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                            ["Animations"] = new JsonObject
                            {
                                // 3. A keyframe at 1 s, written as "1".
                                [nameof(RectShape.Width)] = new JsonObject
                                {
                                    [KeyFrameShorthand.PropertyName] = new JsonArray(
                                        new JsonArray(0, 100),
                                        new JsonArray("1", 200)
                                    ),
                                },
                            },
                        }
                    ),
                }
            ),
        };
        CallToolResult applied = await client.CallToolAsync(
            "apply_edit",
            new Dictionary<string, object?> { ["patch"] = patch, ["schemaVersion"] = SchemaVersion.Current }
        );
        ToolResult<ApplyEditResponse> appliedResult = ToolResultReader.Read<ApplyEditResponse>(applied);
        Assert.That(appliedResult.IsSuccess, Is.True, appliedResult.Error?.Message);

        CallToolResult summary = await client.CallToolAsync("read_document_summary", new Dictionary<string, object?>());
        ToolResult<DocumentSummaryResponse> summaryResult = ToolResultReader.Read<DocumentSummaryResponse>(summary);
        Assert.That(summaryResult.IsSuccess, Is.True, summaryResult.Error?.Message);
        ElementSummary element = summaryResult.Value!.Elements.Single();

        CallToolResult document = await client.CallToolAsync("read_document", new Dictionary<string, object?>());
        JsonObject root = ToolResultReader.Read<ReadDocumentResponse>(document).Value!.Document!;
        JsonArray keyFrames = root["Elements"]![0]!["Objects"]![0]!["Animations"]![nameof(RectShape.Width)]![
            "KeyFrames"
        ]!.AsArray();

        Assert.Multiple(() =>
        {
            Assert.That(element.Start, Is.EqualTo("00:00:02"));
            Assert.That(element.Length, Is.EqualTo("00:00:01"));
            Assert.That(
                keyFrames.Select(keyFrame => keyFrame!["KeyTime"]!.GetValue<string>()),
                Is.EqualTo(new[] { "00:00:00", "00:00:01" })
            );
        });
    }

    // --- Document fields read by apply_edit ---

    [TestCase("2", "1", 2.0, 1.0)]
    [TestCase(2, 1, 2.0, 1.0)]
    [TestCase(0.5, 1.5, 0.5, 1.5)]
    [TestCase("0.5", "1.25", 0.5, 1.25)]
    [TestCase("00:00:02", "00:00:01", 2.0, 1.0)]
    [TestCase("00:00:02", 1, 2.0, 1.0)]
    [TestCase(2, "00:00:01", 2.0, 1.0)]
    [TestCase("2", 1, 2.0, 1.0)]
    // hh:mm, as TimeSpan reads it.
    [TestCase("0:08", "1", 480.0, 1.0)]
    public void An_inserted_Element_reads_Start_and_Length_as_seconds_or_as_a_time_span(
        object start,
        object length,
        double expectedStart,
        double expectedLength
    )
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(patch: InsertRect(Json(start), Json(length)), schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(expectedStart)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(expectedLength)));
        });
    }

    // Half a frame at 30 fps twice ends on frame 1, whether the start and the length are numbers, texts or one of each, as
    // the end of two TimeSpan strings does.
    [TestCase(0.0166667, 0.0166667)]
    [TestCase("0.0166667", "0.0166667")]
    [TestCase(0.0166667, "0.0166667")]
    [TestCase("0.0166667", 0.0166667)]
    public void An_inserted_Element_ends_on_the_same_frame_whether_its_times_are_numbers_or_texts(
        object start,
        object length
    )
    {
        var rate = new Rational(30, 1);
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = rate;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(patch: InsertRect(Json(start), Json(length)), schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Element element = scene.Children.Single();
        Assert.That(element.Start.Value + element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, rate)));
    }

    [TestCase(5)]
    [TestCase("5")]
    [TestCase("00:00:05")]
    public void An_existing_Element_takes_a_new_Length_as_seconds_or_as_a_time_span(object length)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject
                {
                    ["Elements"] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                            [nameof(Element.Length)] = Json(length),
                        }
                    ),
                },
                schemaVersion: SchemaVersion.Current
            );

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [TestCase(12)]
    [TestCase("12")]
    [TestCase("00:00:12")]
    public void The_scene_takes_a_new_Duration_as_seconds_or_as_a_time_span(object duration)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject { [nameof(Scene.Duration)] = Json(duration) },
                schemaVersion: SchemaVersion.Current
            );

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
    }

    // A KeyTime in the long form of a keyframe is a document field like any other.
    [TestCase(1)]
    [TestCase("1")]
    [TestCase("1.0")]
    [TestCase("00:00:01")]
    public void A_long_form_KeyTime_reads_as_seconds_or_as_a_time_span(object keyTime)
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                    [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>)),
                            [nameof(KeyFrame.KeyTime)] = Json(keyTime),
                            [nameof(KeyFrame<float>.Value)] = 50,
                        }
                    ),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(
            RequireOpacityAnimation(scene).KeyFrames.Single().KeyTime.Value,
            Is.EqualTo(MediaTime.FromSeconds(1))
        );
    }

    [TestCase("8s")]
    [TestCase("abc")]
    [TestCase(1e20)]
    public void A_document_time_that_is_neither_form_is_rejected_and_names_both(object start)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(patch: InsertRect(Json(start), Json(1)), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That($"{apply.Error.Message} {apply.Error.Hint}", Does.Contain("seconds").And.Contain("00:00:08"));
            Assert.That(scene.Children, Is.Empty);
        });
    }

    // A time outside the Element is warned about in the units the agent wrote, not in days.
    [TestCase(3)]
    [TestCase("3")]
    public void A_relative_KeyTime_past_the_Element_warns_whatever_form_it_is_written_in(object keyTime)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                    [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>)),
                            [nameof(KeyFrame.KeyTime)] = Json(keyTime),
                            [nameof(KeyFrame<float>.Value)] = 100,
                        }
                    ),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(
                apply.Value!.Validation,
                Has.One.Matches<ValidationOutcome>(outcome =>
                    outcome is { Status: ValidationStatus.Warning, Message: { } message }
                    && message.Contains("00:00:03", StringComparison.Ordinal)
                    && message.Contains("outside Element", StringComparison.Ordinal)
                )
            );
        });
    }

    // The edit may as well be a whole desired document, which the agent read and changed.
    [TestCase(5)]
    [TestCase("5")]
    public void A_desired_document_reads_a_number_as_seconds(object length)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        ((JsonObject)((JsonArray)desired["Elements"]!)[0]!)[nameof(Element.Length)] = Json(length);

        ToolResult<ApplyEditResponse> apply = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    // An edit that is not an agent's, such as a duplicate, holds the flicks that files do. These tests keep the seconds
    // of an agent from reaching such an edit.
    [Test]
    public void A_reconciler_that_is_not_an_agents_reads_a_number_as_flicks()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        ((JsonArray)desired["Elements"]!).Add(
            InsertRect(Json(705_600_000), Json(1_411_200_000))["Elements"]![0]!.DeepClone()
        );

        new Reconciler(session.Fonts).Apply(session, desired);

        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void A_reconciler_for_an_agent_reads_the_same_numbers_as_seconds()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        ((JsonArray)desired["Elements"]!).Add(InsertRect(Json(1), Json(2))["Elements"]![0]!.DeepClone());

        new Reconciler(session.Fonts) { ReadsNumbersAsSeconds = true }.Apply(session, desired);

        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    // duplicate_object puts the flick counts of a copy into the document it applies; they keep their exact value.
    [Test]
    public void Duplicating_an_object_keeps_the_exact_flicks_of_its_keyframes()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();
        var animation = new KeyFrameAnimation<float>();
        // Off every tick and frame, so that only flicks read as flicks give these back.
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = new MediaTime(987_654_321) }, Value = { Value = 10 } },
            out _
        );
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = new MediaTime(1_234_567_891) }, Value = { Value = 20 } },
            out _
        );
        rect.Opacity.SetKeyFrameAnimation(animation);

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = (RectShape)element.Objects[1];
        Assert.That(
            copy.Opacity.GetKeyFrameAnimation()!.KeyFrames.Select(keyFrame => keyFrame.KeyTime.Value.Flicks),
            Is.EqualTo(new long[] { 987_654_321, 1_234_567_891 })
        );
    }

    // --- The $kf shorthand ---

    // A number and its text land on the same time.
    [TestCase(1, 1.0)]
    [TestCase("1", 1.0)]
    [TestCase("1.0", 1.0)]
    [TestCase(0.5, 0.5)]
    [TestCase("0.5", 0.5)]
    [TestCase("00:00:01", 1.0)]
    [TestCase("00:00:01.500", 1.5)]
    // hh:mm, as TimeSpan reads it.
    [TestCase("0:08", 480.0)]
    public void A_shorthand_time_reads_as_seconds_or_as_a_time_span(object time, double expectedSeconds)
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    [KeyFrameShorthand.PropertyName] = new JsonArray(
                        new JsonArray(0, 0),
                        new JsonArray(Json(time), 100)
                    ),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(
            RequireOpacityAnimation(scene).KeyFrames[1].KeyTime.Value,
            Is.EqualTo(MediaTime.FromSeconds(expectedSeconds))
        );
    }

    [TestCase("t", "2")]
    [TestCase("t", 2)]
    [TestCase("keyTime", "2")]
    [TestCase("KeyTime", 2)]
    public void A_shorthand_object_entry_takes_its_time_as_seconds_or_as_a_time_span(string member, object time)
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    [KeyFrameShorthand.PropertyName] = new JsonArray(
                        new JsonObject { [member] = Json(time), ["v"] = 100 }
                    ),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(
            RequireOpacityAnimation(scene).KeyFrames.Single().KeyTime.Value,
            Is.EqualTo(MediaTime.FromSeconds(2))
        );
    }

    [TestCase("1")]
    [TestCase(1)]
    public void The_shorthand_expands_a_number_and_its_text_to_the_same_KeyTime(object time)
    {
        var shorthand = new JsonObject
        {
            [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(Json(time), 200)),
        };

        JsonObject expanded = KeyFrameShorthand.Expand(shorthand, typeof(float));

        Assert.That(
            expanded[nameof(IKeyFrameAnimation.KeyFrames)]![0]![nameof(KeyFrame.KeyTime)]!.GetValue<string>(),
            Is.EqualTo("00:00:01")
        );
    }

    [TestCase("8s")]
    [TestCase("abc")]
    [TestCase("")]
    public void A_shorthand_time_that_is_neither_form_is_rejected_with_the_keyframe_index_and_both_forms(string time)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, 0), new JsonArray(time, 100)),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 1"));
            Assert.That(apply.Error.Hint, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    // A number that no time can be is rejected with the same forms.
    [TestCase(1e20)]
    [TestCase("1e20")]
    [TestCase(double.NaN)]
    public void A_shorthand_time_out_of_range_is_rejected_with_the_keyframe_index_and_both_forms(object time)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    [KeyFrameShorthand.PropertyName] = new JsonArray(
                        new JsonArray(0, 0),
                        new JsonArray(Json(time), 100)
                    ),
                }
            ),
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 1"));
            Assert.That(apply.Error.Hint, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    private static JsonNode Json(object value) =>
        value switch
        {
            string text => JsonValue.Create(text)!,
            int number => JsonValue.Create(number)!,
            double number => JsonValue.Create(number)!,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static JsonObject InsertRect(JsonNode start, JsonNode length)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    [nameof(Element.Start)] = start,
                    [nameof(Element.Length)] = length,
                    [nameof(Element.Objects)] = new JsonArray(
                        new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)) }
                    ),
                }
            ),
        };
    }

    private static JsonObject OpacityAnimationPatch(Element element, JsonObject animation)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = element.Objects.Single().Id.Value.ToString(),
                            ["Animations"] = new JsonObject { [nameof(RectShape.Opacity)] = animation },
                        }
                    ),
                }
            ),
        };
    }

    private static IKeyFrameAnimation RequireOpacityAnimation(Scene scene)
    {
        var shape = (RectShape)scene.Children.Single().Objects.Single();
        IProperty property = shape.Properties.Single(item => item.Name == nameof(RectShape.Opacity));
        Assert.That(property.GetKeyFrameAnimation(), Is.Not.Null);
        return property.GetKeyFrameAnimation()!;
    }

    private static (EditTools Tools, Scene Scene, Element Element) CreateSceneWithRect()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        element.AddObject(new RectShape { Name = { Value = "plate" } });

        var session = new AgentToolkitTestSession(scene);
        return (session.CreateEditTools(), scene, element);
    }
}
