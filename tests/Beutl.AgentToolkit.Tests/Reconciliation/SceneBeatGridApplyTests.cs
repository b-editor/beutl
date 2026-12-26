using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// The beat grid belongs to the scene (#5745), so an agent sets it with apply_edit like the frame rate.
[TestFixture]
public sealed class SceneBeatGridApplyTests
{
    [Test]
    public void Apply_edit_patch_sets_the_scene_beat_grid_and_keeps_what_it_omits()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        string root = TestWorkspace.CreateDirectory();
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(6)
            )
        );
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        ToolResult<ApplyEditResponse> first = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Bpm)] = 138.46,
                [nameof(Scene.BeatSubdivisions)] = 2,
                [nameof(Scene.BeatOffset)] = "00:00:00.5",
            },
            schemaVersion: SchemaVersion.Current
        );
        Assert.That(first.IsSuccess, Is.True, first.Error?.Message);

        ToolResult<ApplyEditResponse> second = tools.ApplyEdit(
            patch: new JsonObject { [nameof(Scene.Bpm)] = 90 },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(second.IsSuccess, Is.True, second.Error?.Message);
            Assert.That(session.Scene.Bpm.Value, Is.EqualTo(90));
            Assert.That(session.Scene.BeatSubdivisions.Value, Is.EqualTo(2));
            Assert.That(session.Scene.BeatOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }
}
