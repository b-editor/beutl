using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Tools;

// The tools for what the timeline does in one step: freeze frame, paste settings, level volume, and scenes made of elements.
public sealed partial class TimelineEditToolsTests
{
    [Test]
    public async Task Freeze_frame_puts_a_still_in_or_stops_the_picture_up_to_its_end()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element picture = AddElement(scene, 1, 4);
        Element sound = AddElement(scene, 1, 4, layer: 1);
        Element title = AddElement(scene, 6, 1, layer: 2);
        picture.AddObject(new SourceVideo());
        sound.AddObject(new SourceSound());
        title.AddObject(new TextBlock());
        scene.Groups.Add([picture.Id.Value, sound.Id.Value]);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);

        var inserted = await CallAsync<FreezeFrameResponse>(server.Client, "freeze_frame",
            ("elementId", Id(picture)), ("timeSeconds", 3.01), ("durationSeconds", 2));

        Assert.That(inserted.IsSuccess, Is.True, inserted.Error?.Message);
        Element[] stills = [.. inserted.Value!.StillElementIds.Select(id => scene.Children.Single(element => Id(element) == id))];
        Assert.Multiple(() =>
        {
            Assert.That(stills.Select(still => (still.Range, still.ZIndex.Value)),
                Is.EqualTo(new[] { (TimeRange.FromSeconds(3, 2), 0), (TimeRange.FromSeconds(3, 2), 1) }));
            Assert.That(((SourceVideo)stills[0].Objects.Single()).Speed.Value, Is.Zero);
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(inserted.Value.CreatedElementIds, Has.Count.EqualTo(4));
        });
        await UndoOnlyEditAsync(server.Client);
        Assert.That(scene.Children, Is.EquivalentTo(new[] { picture, sound, title }));

        var stopped = await CallAsync<FreezeFrameResponse>(server.Client, "freeze_frame",
            ("elementId", Id(picture)), ("timeSeconds", 3));

        Assert.That(stopped.IsSuccess, Is.True, stopped.Error?.Message);
        Element end = scene.Children.Single(element => Id(element) == stopped.Value!.StillElementIds.Single());
        Assert.Multiple(() =>
        {
            Assert.That(end.Range, Is.EqualTo(TimeRange.FromSeconds(3, 2)));
            Assert.That(sound.Range, Is.EqualTo(TimeRange.FromSeconds(1, 4)));
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        });
    }

    [Test]
    public async Task Freeze_frame_names_every_linked_video_that_it_stopped()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element first = AddElement(scene, 1, 4), second = AddElement(scene, 1, 4, layer: 1);
        first.AddObject(new SourceVideo());
        second.AddObject(new SourceVideo());
        scene.Groups.Add([first.Id.Value, second.Id.Value]);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);

        // From their start on, both stop as they are, and nothing is created.
        var stopped = await CallAsync<FreezeFrameResponse>(server.Client, "freeze_frame", ("elementId", Id(second)), ("timeSeconds", 1));

        Assert.That(stopped.IsSuccess, Is.True, stopped.Error?.Message);
        Assert.That(stopped.Value!.StillElementIds, Is.EqualTo(new[] { Id(second), Id(first) }));
        Assert.That(stopped.Value.CreatedElementIds, Is.Empty);
    }

    [Test]
    public async Task Freeze_frame_is_refused_where_nothing_can_stop_or_move()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element picture = AddElement(scene, 1, 4);
        Element title = AddElement(scene, 6, 1, layer: 2);
        picture.AddObject(new SourceVideo());
        title.AddObject(new TextBlock());
        title.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);

        foreach ((Element element, double time, double? length, string? target) in new[]
                 {
                     (picture, 9, (double?)1, "timeSeconds"),
                     (picture, 3, 0, "durationSeconds"),
                     (picture, 3, 1, Id(picture)),
                     (title, 6, 1, Id(title)),
                 })
        {
            var result = await CallAsync<FreezeFrameResponse>(server.Client, "freeze_frame",
                ("elementId", Id(element)), ("timeSeconds", time), ("durationSeconds", length!));
            Assert.That((result.Error?.Code, result.Error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, target)));
        }

        Assert.That(scene.Children, Is.EquivalentTo(new[] { picture, title }));
        Assert.That(session.History.UndoCount, Is.Zero);
    }

    [Test]
    public async Task Settings_are_copied_by_kind_and_content_stays()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element source = AddElement(scene, 0, 1);
        Element target = AddElement(scene, 1, 1);
        Element locked = AddElement(scene, 2, 1);
        source.AddObject(new TextBlock { Text = { Value = "Source" }, Size = { Value = 90 }, Opacity = { Value = 40 }, FilterEffect = { Value = new Blur() } });
        target.AddObject(new TextBlock { Text = { Value = "Target" }, Size = { Value = 20 } });
        locked.AddObject(new TextBlock { Text = { Value = "Locked" } });
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        var text = (TextBlock)target.Objects.Single();

        var look = await CallAsync<CopyElementSettingsResponse>(server.Client, "copy_element_settings",
            ("sourceElementId", Id(source)), ("targetElementIds", new[] { Id(target), Id(locked) }), ("kinds", new[] { "text", "effects" }));

        Assert.That(look.IsSuccess, Is.True, look.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(look.Value!.Kinds, Is.EquivalentTo(new[] { "text", "effects" }));
            Assert.That(look.Value.ChangedElementIds, Is.EqualTo(new[] { Id(target) }));
            Assert.That(look.Value.SkippedLockedElementIds, Is.EqualTo(new[] { Id(locked) }));
            Assert.That((text.Text.Value, text.Size.Value, text.Opacity.Value), Is.EqualTo(("Target", 90f, 100f)));
            Assert.That(EffectsOf(text).Single(), Is.TypeOf<Blur>().And.Not.SameAs(((TextBlock)source.Objects.Single()).FilterEffect.Value));
        });
        await UndoOnlyEditAsync(server.Client);
        Assert.That(text.Size.Value, Is.EqualTo(20f));
        Assert.That(EffectsOf(text), Is.Empty);

        // A target that takes none of it is not among the changed ones.
        Element picture = AddElement(scene, 3, 1);
        picture.AddObject(new SourceVideo());
        var some = await CallAsync<CopyElementSettingsResponse>(server.Client, "copy_element_settings",
            ("sourceElementId", Id(source)), ("targetElementIds", new[] { Id(target), Id(picture) }), ("kinds", new[] { "text" }));
        Assert.That(some.Value?.ChangedElementIds, Is.EqualTo(new[] { Id(target) }), some.Error?.Message);

        var unknown = await CallAsync<CopyElementSettingsResponse>(server.Client, "copy_element_settings",
            ("sourceElementId", Id(source)), ("targetElementIds", new[] { Id(target) }), ("kinds", new[] { "content" }));
        var missing = await CallAsync<CopyElementSettingsResponse>(server.Client, "copy_element_settings",
            ("sourceElementId", Id(source)), ("targetElementIds", new[] { Id(target) }), ("kinds", new[] { "speed" }));
        Assert.Multiple(() =>
        {
            Assert.That(unknown.Error?.Message, Does.Contain("'content' is no kind of settings"));
            Assert.That(missing.Error?.Message, Does.Contain("It has").And.Contain("text").And.Contain("effects"));
        });

        static FilterEffect[] EffectsOf(TextBlock block)
            => block.FilterEffect.Value is FilterEffectGroup group ? [.. group.Children] : block.FilterEffect.Value is { } effect ? [effect] : [];
    }

    [Test]
    public async Task Elements_become_a_scene_that_is_saved_and_expanded_again()
    {
        (InProcessAgentToolkitServer server, FileEditingSession session) = await StartProjectAsync();
        await using var _ = server;
        Scene scene = session.Scene;
        Element line = AddElement(scene, 2, 3, layer: 1);
        Element name = AddElement(scene, 2, 3, layer: 2);
        Element other = AddElement(scene, 0, 8);
        line.AddObject(new RectShape { Width = { Value = 100 }, Height = { Value = 4 } });
        name.AddObject(new TextBlock { Text = { Value = "Name: card" } });
        other.AddObject(new RectShape { Width = { Value = 10 }, Height = { Value = 10 } });
        ToolResultReader.Read<object>(await server.Client.CallToolAsync("save_project"));
        session.History.Clear();

        var combined = await CallAsync<CombineIntoSceneResponse>(server.Client, "combine_into_scene",
            ("elementIds", new[] { Id(line), Id(name) }));

        Assert.That(combined.IsSuccess, Is.True, combined.Error?.Message);
        Element placed = scene.Children.Single(element => element != other);
        Scene made = session.Project.Items.OfType<Scene>().Single(item => item != scene);
        Assert.Multiple(() =>
        {
            Assert.That(combined.Value!.PlacedElementIds, Is.EqualTo(new[] { Id(placed) }));
            Assert.That((combined.Value.SceneId, combined.Value.SceneName), Is.EqualTo((made.Id.Value.ToString(), "Name  card")));
            Assert.That(combined.Value.Warnings, Is.Null);
            Assert.That(placed.Range, Is.EqualTo(TimeRange.FromSeconds(2, 3)));
            Assert.That(made.Children.Select(Id), Is.EquivalentTo(new[] { Id(line), Id(name) }));
        });

        ToolResultReader.Read<object>(await server.Client.CallToolAsync("save_project"));
        Project saved = CoreSerializer.RestoreFromUri<Project>(session.Project.Uri!);
        Assert.That(saved.Items.OfType<Scene>().Select(item => item.Children.Count), Is.EqualTo(new[] { 2, 2 }));

        var expanded = await CallAsync<ExpandSceneResponse>(server.Client, "expand_scene", ("elementId", Id(placed)));

        Assert.That(expanded.IsSuccess, Is.True, expanded.Error?.Message);
        Element[] back = [.. scene.Children.Where(element => element != other).OrderBy(element => element.ZIndex.Value)];
        Assert.Multiple(() =>
        {
            Assert.That(expanded.Value!.CreatedElementIds, Is.EquivalentTo(back.Select(Id)));
            Assert.That(back.Select(element => element.Objects.Single().GetType()), Is.EqualTo(new[] { typeof(RectShape), typeof(TextBlock) }));
            Assert.That(back.Select(element => element.Range), Is.All.EqualTo(TimeRange.FromSeconds(2, 3)));
            Assert.That(session.Project.Items, Has.Count.EqualTo(2), "The scene stays in the project.");
        });
    }

    [Test]
    public async Task Undoing_a_combined_scene_takes_it_out_of_the_project_again()
    {
        (InProcessAgentToolkitServer server, FileEditingSession session) = await StartProjectAsync();
        await using var _ = server;
        Scene scene = session.Scene;
        Element first = AddElement(scene, 0, 3);
        Element second = AddElement(scene, 1, 3, layer: 1);
        first.AddObject(new RectShape());
        second.AddObject(new RectShape());
        session.History.Commit();
        session.History.Clear();

        var combined = await CallAsync<CombineIntoSceneResponse>(server.Client, "combine_into_scene",
            ("elementIds", new[] { Id(first), Id(second) }));
        Assert.That(combined.IsSuccess, Is.True, combined.Error?.Message);
        await UndoOnlyEditAsync(server.Client);

        Assert.Multiple(() =>
        {
            Assert.That(session.Project.Items, Is.EqualTo(new[] { scene }));
            Assert.That(scene.Children, Is.EquivalentTo(new[] { first, second }));
        });
        var alone = await CallAsync<CombineIntoSceneResponse>(server.Client, "combine_into_scene", ("elementIds", new[] { Id(first) }));
        var nothing = await CallAsync<ExpandSceneResponse>(server.Client, "expand_scene", ("elementId", Id(first)));
        Assert.That(new[] { alone.Error?.Target, nothing.Error?.Target }, Is.EqualTo(new[] { "elementIds", "elementId" }));
    }

    [Test]
    public async Task Volumes_meet_at_the_target_and_each_element_is_reported()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.SampleRate.Value = 48000;
        Element loud = AddTone(scene, "loud.wav", -12, start: 0);
        Element quiet = AddTone(scene, "quiet.wav", -24, start: 2);
        Element silent = AddTone(scene, "silent.wav", -200, start: 4);
        // Kept for recovery, which a copy of the scene does not tell.
        Element kept = AddTone(scene, "kept.wav", -24, start: 6);
        kept.SuppressedStorageSource = new SuppressedStorageSource([], kept.Uri!);
        using var session = new AgentToolkitTestSession(scene);
        await using InProcessAgentToolkitServer server = await StartAsync(session);
        string[] ids = [Id(loud), Id(quiet), Id(silent), Id(kept)];

        var byReference = await CallAsync<LevelElementVolumesResponse>(server.Client, "level_element_volumes",
            ("elementIds", ids), ("referenceElementId", Id(loud)));

        Assert.That(byReference.IsSuccess, Is.True, byReference.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(byReference.Value!.TargetLufs, Is.EqualTo(-12).Within(0.2));
            Assert.That(byReference.Value.Elements.Select(element => element.ElementId), Is.EqualTo(ids));
            Assert.That(byReference.Value.Elements.Select(element => element.Status), Is.EqualTo(new[] { "even", "changed", "silent", "locked" }));
            Assert.That(byReference.Value.Elements[1].GainDb, Is.EqualTo(12).Within(0.2));
            Assert.That(GainOf(quiet), Is.EqualTo(398).Within(8));
            Assert.That(GainOf(loud), Is.EqualTo(100));
            Assert.That(GainOf(kept), Is.EqualTo(100));
        });
        await UndoOnlyEditAsync(server.Client);
        Assert.That(GainOf(quiet), Is.EqualTo(100));

        var toValue = await CallAsync<LevelElementVolumesResponse>(server.Client, "level_element_volumes",
            ("elementIds", new[] { Id(loud) }), ("loudnessLufs", -18));
        Assert.That(toValue.IsSuccess, Is.True, toValue.Error?.Message);
        Assert.That(GainOf(loud), Is.EqualTo(50).Within(1));

        var both = await CallAsync<LevelElementVolumesResponse>(server.Client, "level_element_volumes",
            ("elementIds", ids), ("loudnessLufs", -18), ("referenceElementId", Id(loud)));
        var alone = await CallAsync<LevelElementVolumesResponse>(server.Client, "level_element_volumes", ("elementIds", new[] { Id(loud) }));
        Assert.That(new[] { both.Error?.Target, alone.Error?.Target }, Is.EqualTo(new[] { "referenceElementId", "elementIds" }));

        static float GainOf(Element element) => element.Objects.OfType<SourceSound>().Single().Gain.Value;
    }

    private static async Task<(InProcessAgentToolkitServer Server, FileEditingSession Session)> StartProjectAsync()
    {
        InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        var create = ToolResultReader.Read<CreateProjectResponse>(await server.Client.CallToolAsync(
            "create_project", new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(TestWorkspace.CreateDirectory(), "Actions.bep"),
                ["width"] = 1920,
                ["height"] = 1080,
                ["frameRate"] = 30,
                ["duration"] = "00:00:10"
            }));
        Assert.That(create.IsSuccess, Is.True, create.Error?.Message);
        return (server, (FileEditingSession)server.Services.GetRequiredService<AgentSessionManager>().RequireSession());
    }

    // A second of a sine, whose level in dBFS is also its loudness in LUFS on two channels.
    private static Element AddTone(Scene scene, string name, double level, double start)
    {
        const int SampleRate = 48000;
        string path = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, name);
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)))
        {
            for (int i = 0; i < SampleRate; i++)
            {
                float sample = (float)(Math.Pow(10, level / 20) * Math.Sin(2 * Math.PI * 1000 * i / SampleRate));
                writer.WriteSample(sample);
                writer.WriteSample(sample);
            }
        }

        Element element = AddElement(scene, start, 1);
        element.AddObject(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        return element;
    }
}
