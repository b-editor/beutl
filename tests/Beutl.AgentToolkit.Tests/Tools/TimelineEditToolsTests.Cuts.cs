using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed partial class TimelineEditToolsTests
{
    [Test]
    public async Task Detect_cuts_by_path_works_without_a_session()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string path = Path.Combine(workspace, "shots.testcuts");
        File.WriteAllBytes(path, []);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);
        RegisterCutsDecoder(server);

        CallToolResult call = await server.Client.CallToolAsync(
            "detect_cuts",
            new Dictionary<string, object?> { ["path"] = path }
        );
        ToolResult<DetectCutsResponse> result = ToolResultReader.Read<DetectCutsResponse>(call);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        DetectCutsResponse response = result.Value!;
        JsonObject value = JsonNode.Parse(call.Content.OfType<TextContentBlock>().Single().Text)!["value"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(response.Target, Is.EqualTo("file"));
            Assert.That(response.DurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.FrameRate, Is.EqualTo(30).Within(1e-6));
            Assert.That(response.AnalyzedStartSeconds, Is.EqualTo(0).Within(1e-6));
            Assert.That(response.AnalyzedEndSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.SampleStrideFrames, Is.EqualTo(1));
            Assert.That(response.Cuts, Has.Count.EqualTo(2));
            Assert.That(response.Cuts[0].TimeSeconds, Is.EqualTo(1).Within(1.0 / 30));
            Assert.That(response.Cuts[0].FrameIndex, Is.EqualTo(30));
            Assert.That(response.Cuts[0].Score, Is.GreaterThan(0.3));
            Assert.That(response.Cuts[1].TimeSeconds, Is.EqualTo(2).Within(1.0 / 30));
            Assert.That(response.Cuts[1].FrameIndex, Is.EqualTo(60));
            Assert.That(response.Shots, Has.Count.EqualTo(3));
            Assert.That(response.Shots.Select(shot => shot.Index), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(response.Shots[0].StartSeconds, Is.EqualTo(0).Within(1e-6));
            Assert.That(response.Shots[0].EndSeconds, Is.EqualTo(1).Within(1.0 / 30));
            Assert.That(response.Shots[1].StartSeconds, Is.EqualTo(1).Within(1.0 / 30));
            Assert.That(response.Shots[1].EndSeconds, Is.EqualTo(2).Within(1.0 / 30));
            Assert.That(response.Shots[2].StartSeconds, Is.EqualTo(2).Within(1.0 / 30));
            Assert.That(response.Shots[2].EndSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.Shots.All(shot => shot.DurationSeconds > 0), Is.True);
            Assert.That(value.ContainsKey("sceneStartSeconds"), Is.False);
        });
    }

    [Test]
    public async Task Detect_cuts_by_path_accepts_a_file_window()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string path = Path.Combine(workspace, "shots.testcuts");
        File.WriteAllBytes(path, []);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);
        RegisterCutsDecoder(server);

        ToolResult<DetectCutsResponse> result = await DetectAsync(
            server.Client,
            ("path", path),
            ("startSeconds", 0.5),
            ("durationSeconds", 1.0)
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.AnalyzedStartSeconds, Is.EqualTo(0.5).Within(1e-6));
            Assert.That(result.Value.AnalyzedEndSeconds, Is.EqualTo(1.5).Within(1e-6));
            Assert.That(result.Value.Cuts, Has.Count.EqualTo(1));
            Assert.That(result.Value.Cuts[0].TimeSeconds, Is.EqualTo(1).Within(1.0 / 30));
            Assert.That(result.Value.Cuts[0].FrameIndex, Is.EqualTo(30));
            Assert.That(result.Value.Shots, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Detect_cuts_on_an_element_reports_timeline_seconds_and_can_be_passed_to_split_elements()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        scene.Start.Value = MediaTime.FromSeconds(2);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 5, 3);
        AddVideo(element, path);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<DetectCutsResponse> detected = await DetectAsync(server.Client, ("elementId", Id(element)));

        Assert.That(detected.IsSuccess, Is.True, detected.Error?.Message);
        DetectCutsResponse response = detected.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.Target, Is.EqualTo("element"));
            Assert.That(response.DurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.FrameRate, Is.EqualTo(30).Within(1e-6));
            Assert.That(response.AnalyzedStartSeconds, Is.EqualTo(5).Within(1e-6));
            Assert.That(response.AnalyzedEndSeconds, Is.EqualTo(8).Within(1e-6));
            Assert.That(response.SceneStartSeconds, Is.EqualTo(2).Within(1e-6));
            Assert.That(response.SampleStrideFrames, Is.EqualTo(1));
            Assert.That(response.Cuts, Has.Count.EqualTo(2));
            Assert.That(response.Cuts[0].TimeSeconds, Is.EqualTo(6).Within(1.0 / 30));
            Assert.That(response.Cuts[0].FrameIndex, Is.EqualTo(30));
            Assert.That(response.Cuts[1].TimeSeconds, Is.EqualTo(7).Within(1.0 / 30));
            Assert.That(response.Cuts[1].FrameIndex, Is.EqualTo(60));
            Assert.That(response.Shots, Has.Count.EqualTo(3));
            Assert.That(response.Shots.Select(shot => shot.Index), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(response.Shots[0].StartSeconds, Is.EqualTo(5).Within(1e-6));
            Assert.That(response.Shots[0].EndSeconds, Is.EqualTo(6).Within(1.0 / 30));
            Assert.That(response.Shots[1].StartSeconds, Is.EqualTo(6).Within(1.0 / 30));
            Assert.That(response.Shots[1].EndSeconds, Is.EqualTo(7).Within(1.0 / 30));
            Assert.That(response.Shots[2].StartSeconds, Is.EqualTo(7).Within(1.0 / 30));
            Assert.That(response.Shots[2].EndSeconds, Is.EqualTo(8).Within(1e-6));
            Assert.That(response.Shots.Sum(shot => shot.DurationSeconds), Is.EqualTo(3).Within(1e-6));
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });

        ToolResult<TimelineEditResponse> split = await CallAsync(
            server.Client,
            "split_elements",
            ("elementIds", new[] { Id(element) }),
            ("timeSeconds", response.Cuts[0].TimeSeconds)
        );

        Assert.That(split.IsSuccess, Is.True, split.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(split.Value!.Changed, Is.True);
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(scene.Children.Count(child => child.Start.Value == MediaTime.FromSeconds(6)), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Detect_cuts_analyzes_a_locked_clip()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 0, 3);
        AddVideo(element, path);
        element.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<DetectCutsResponse> result = await DetectAsync(server.Client, ("elementId", Id(element)));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Cuts, Has.Count.EqualTo(2));
            Assert.That(result.Value.Cuts.Select(cut => cut.FrameIndex), Is.EqualTo(new[] { 30L, 60L }));
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Detect_cuts_rejects_both_or_neither_target_without_a_session(bool both)
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);
        var arguments = new Dictionary<string, object?>();
        if (both)
        {
            arguments["path"] = Path.Combine(workspace, "missing.mp4");
            arguments["elementId"] = Guid.NewGuid().ToString();
        }

        ToolResult<DetectCutsResponse> result = ToolResultReader.Read<DetectCutsResponse>(
            await server.Client.CallToolAsync("detect_cuts", arguments)
        );

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public async Task Detect_cuts_rejects_a_relative_path_without_a_session()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );

        ToolResult<DetectCutsResponse> result = await DetectAsync(server.Client, ("path", "relative.mp4"));

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public async Task Detect_cuts_reports_media_not_found_for_a_missing_file_without_a_session()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string path = Path.Combine(workspace, "missing.mp4");
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);

        ToolResult<DetectCutsResponse> result = await DetectAsync(server.Client, ("path", path));

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(result.Error?.Target, Is.EqualTo(path));
        });
    }

    [Test]
    [TestCase(0.0, 0.5, null, null)]
    [TestCase(1.1, 0.5, null, null)]
    [TestCase(0.3, 0.0, null, null)]
    [TestCase(0.3, 3601.0, null, null)]
    [TestCase(0.3, 0.5, -1.0, null)]
    [TestCase(0.3, 0.5, null, 0.0)]
    public async Task Detect_cuts_rejects_out_of_range_parameters_without_a_session(
        double threshold,
        double minIntervalSeconds,
        double? startSeconds,
        double? durationSeconds
    )
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);
        var arguments = new Dictionary<string, object?>
        {
            ["path"] = Path.Combine(workspace, "missing.mp4"),
            ["threshold"] = threshold,
            ["minIntervalSeconds"] = minIntervalSeconds,
        };
        if (startSeconds is { } start)
            arguments["startSeconds"] = start;
        if (durationSeconds is { } duration)
            arguments["durationSeconds"] = duration;

        ToolResult<DetectCutsResponse> result = ToolResultReader.Read<DetectCutsResponse>(
            await server.Client.CallToolAsync("detect_cuts", arguments)
        );

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public async Task Detect_cuts_rejects_a_window_outside_the_clip()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 0, 3);
        AddVideo(element, path);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<DetectCutsResponse> result = await DetectAsync(
            server.Client,
            ("elementId", Id(element)),
            ("startSeconds", 4.0)
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }

    [Test]
    public async Task An_element_without_video_is_rejected_by_both_cut_tools()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, 0, 3);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);

        ToolResult<DetectCutsResponse> detect = await DetectAsync(server.Client, ("elementId", Id(element)));
        ToolResult<TimelineEditResponse> split = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(element) })
        );

        Assert.Multiple(() =>
        {
            Assert.That(detect.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(split.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Split_on_cuts_splits_two_clips_into_three_pieces_and_undoes_as_one_step(bool useLayers)
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element first = AddElement(scene, 0, 3);
        Element second = AddElement(scene, 4, 3);
        AddVideo(first, path);
        AddVideo(second, path);
        TimeRange[] before = [first.Range, second.Range];
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<TimelineEditResponse> result = useLayers
            ? await CallAsync(server.Client, "split_on_cuts", ("layers", new[] { 0 }))
            : await CallAsync(server.Client, "split_on_cuts", ("elementIds", new[] { Id(first), Id(second) }));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element[] created = scene.Children.Where(element => element != first && element != second).ToArray();
        Element[] pieces = scene.Children.OrderBy(element => element.Start.Value).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Changed, Is.True);
            Assert.That(result.Value.CreatedElementIds, Has.Count.EqualTo(4));
            Assert.That(result.Value.CreatedElementIds, Is.EquivalentTo(created.Select(Id)));
            Assert.That(
                pieces.Select(element => element.Start.Value),
                Is.EqualTo(
                    new[]
                    {
                        MediaTime.FromSeconds(0),
                        MediaTime.FromSeconds(1),
                        MediaTime.FromSeconds(2),
                        MediaTime.FromSeconds(4),
                        MediaTime.FromSeconds(5),
                        MediaTime.FromSeconds(6),
                    }
                )
            );
            Assert.That(pieces.Select(element => element.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });
        await UndoOnlyEditAsync(server.Client);
        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Is.EquivalentTo(new[] { first, second }));
            Assert.That(first.Range, Is.EqualTo(before[0]));
            Assert.That(second.Range, Is.EqualTo(before[1]));
        });
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Split_on_cuts_applies_cuts_to_linked_clips_only_when_includeLinked_is_true(bool includeLinked)
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element first = AddElement(scene, 0, 3);
        Element linked = AddElement(scene, 0, 3, layer: 1);
        AddVideo(first, path);
        AddVideo(linked, path);
        scene.Groups.Add(ImmutableHashSet.Create(first.Id.Value, linked.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<TimelineEditResponse> result = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(first) }),
            ("includeLinked", includeLinked)
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Changed, Is.True);
            Assert.That(result.Value.CreatedElementIds, Has.Count.EqualTo(includeLinked ? 4 : 2));
            Assert.That(scene.Children.Count(element => element.ZIndex.Value == 0), Is.EqualTo(3));
            if (includeLinked)
            {
                Assert.That(scene.Children.Count(element => element.ZIndex.Value == 1), Is.EqualTo(3));
                Assert.That(linked.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            }
            else
            {
                Assert.That(
                    scene.Children.Where(element => element.ZIndex.Value == 1),
                    Is.EquivalentTo(new[] { linked })
                );
                Assert.That(linked.Range, Is.EqualTo(TimeRange.FromSeconds(0, 3)));
            }
        });
    }

    [Test]
    public async Task Split_on_cuts_refuses_a_group_with_a_locked_linked_clip()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element clip = AddElement(scene, 1, 3);
        Element linked = AddElement(scene, 1, 3, layer: 1);
        AddVideo(clip, path);
        AddVideo(linked, path);
        linked.IsLocked.Value = true;
        var group = ImmutableHashSet.Create(clip.Id.Value, linked.Id.Value);
        scene.Groups.Add(group);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<TimelineEditResponse> result = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(clip) })
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Target, Is.EqualTo(Id(linked)));
            Assert.That(scene.Children, Is.EquivalentTo(new[] { clip, linked }));
            Assert.That(scene.Groups.Single(), Is.EquivalentTo(new[] { clip.Id.Value, linked.Id.Value }));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }

    [Test]
    public async Task Split_on_cuts_rejects_a_linked_short_segment_and_rolls_back_every_split()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element first = AddElement(scene, 0, 3);
        Element shortLinked = AddElement(scene, 0, 1.01, layer: 1);
        AddVideo(first, path);
        AddVideo(shortLinked, path);
        var group = ImmutableHashSet.Create(first.Id.Value, shortLinked.Id.Value);
        scene.Groups.Add(group);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);

        ToolResult<TimelineEditResponse> result = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(first) })
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Target, Is.EqualTo(Id(first)));
            Assert.That(result.Error?.Hint, Does.Contain("includeLinked"));
            Assert.That(scene.Children, Is.EquivalentTo(new[] { first, shortLinked }));
            Assert.That(first.Range, Is.EqualTo(TimeRange.FromSeconds(0, 3)));
            Assert.That(shortLinked.Range, Is.EqualTo(TimeRange.FromSeconds(0, 1.01)));
            Assert.That(scene.Groups.Single(), Is.EqualTo(group));
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
        });
    }

    [Test]
    public async Task Split_on_cuts_without_cuts_returns_changed_false_and_keeps_history_empty()
    {
        var decoder = new CutsDecoderInfo { ReaderFactory = () => new CutsTestReader(shotStarts: []) };
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 0, 3);
        AddVideo(element, path);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server, decoder);

        ToolResult<TimelineEditResponse> result = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(element) })
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Changed, Is.False);
            Assert.That(result.Value.CreatedElementIds, Is.Empty);
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
        });
    }

    [Test]
    public async Task Split_on_cuts_rejects_analysis_if_a_user_edit_is_flushed_before_application()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 1, 3);
        AddVideo(element, path);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server);
        using IDisposable pendingEdit = session.History.BeforeMutation.Subscribe(_ =>
            element.Start.Value = MediaTime.FromSeconds(3)
        );

        ToolResult<TimelineEditResponse> result = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(element) })
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task A_decoder_that_fails_on_a_frame_reports_media_unsupported_and_changes_nothing()
    {
        var decoder = new CutsDecoderInfo { ReaderFactory = () => new CutsTestReader(failAtFrame: 10) };
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = new Rational(30, 1);
        string path = WriteCutsFile(scene);
        Element element = AddElement(scene, 0, 3);
        AddVideo(element, path);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        RegisterCutsDecoder(server, decoder);

        ToolResult<TimelineEditResponse> split = await CallAsync(
            server.Client,
            "split_on_cuts",
            ("elementIds", new[] { Id(element) })
        );
        ToolResult<DetectCutsResponse> detect = await DetectAsync(server.Client, ("elementId", Id(element)));

        Assert.Multiple(() =>
        {
            Assert.That(split.Error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(split.Error?.Target, Is.EqualTo(Id(element)));
            Assert.That(detect.Error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(detect.Error?.Target, Is.EqualTo(Id(element)));
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(element.Range, Is.EqualTo(TimeRange.FromSeconds(0, 3)));
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
        });
    }

    private static string WriteCutsFile(Scene scene, string name = "shots.testcuts")
    {
        string path = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static void AddVideo(Element element, string path, double offsetSeconds = 0, float speed = 100)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        element.Objects.Add(
            new SourceVideo
            {
                Source = { Value = source },
                OffsetPosition = { Value = MediaTime.FromSeconds(offsetSeconds) },
                Speed = { Value = speed },
            }
        );
    }

    private static CutsDecoderInfo RegisterCutsDecoder(
        InProcessAgentToolkitServer server,
        CutsDecoderInfo? decoder = null
    )
    {
        decoder ??= new CutsDecoderInfo();
        server.Services.GetRequiredService<DecoderRegistry>().Register(decoder);
        return decoder;
    }

    private static async Task<ToolResult<DetectCutsResponse>> DetectAsync(
        McpClient client,
        params (string Key, object Value)[] arguments
    ) =>
        ToolResultReader.Read<DetectCutsResponse>(
            await client.CallToolAsync(
                "detect_cuts",
                arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value)
            )
        );

    private sealed class CutsDecoderInfo : IDecoderInfo
    {
        public string Name => "Cuts Test Decoder";
        public Func<MediaReader>? ReaderFactory { get; set; }

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (!Path.GetExtension(file).Equals(".testcuts", StringComparison.OrdinalIgnoreCase))
                return null;
            return ReaderFactory?.Invoke() ?? new CutsTestReader();
        }

        public IEnumerable<string> VideoExtensions() => [".testcuts"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class CutsTestReader : MediaReader
    {
        private static readonly (byte R, byte G, byte B)[] s_colors =
        [
            (255, 0, 0),
            (0, 255, 0),
            (0, 0, 255),
            (255, 255, 255),
        ];

        private readonly int? _failAtFrame;
        private readonly int[] _shotStarts;
        private readonly VideoStreamInfo _videoInfo;
        private readonly AudioStreamInfo _audioInfo = new("cut-test", Rational.Zero, 44100, 2);

        public CutsTestReader(int? failAtFrame = null, int[]? shotStarts = null)
        {
            _failAtFrame = failAtFrame;
            _shotStarts = shotStarts ?? [30, 60];
            _videoInfo = new VideoStreamInfo("cut-test", 90, new PixelSize(16, 9), new Rational(30, 1));
        }

        public override VideoStreamInfo VideoInfo => _videoInfo;
        public override AudioStreamInfo AudioInfo => _audioInfo;
        public override bool HasVideo => true;
        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            if (frame < 0 || frame >= _videoInfo.NumFrames || frame == _failAtFrame)
            {
                image = null;
                return false;
            }

            (byte r, byte g, byte b) = s_colors[_shotStarts.Count(start => frame >= start)];
            var bitmap = new Bitmap(_videoInfo.FrameSize.Width, _videoInfo.FrameSize.Height);
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(r, g, b, 255));
            image = Ref<Bitmap>.Create(bitmap);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
