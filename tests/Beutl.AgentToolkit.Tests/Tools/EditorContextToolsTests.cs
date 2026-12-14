using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class EditorContextToolsTests
{
    private LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void Live_session_reports_playhead_playback_timeline_view_and_selection()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.Duration.Value = MediaTime.FromSeconds(8);
        Element first = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        first.Name.Value = "Title";
        first.ZIndex.Value = 3;
        Element second = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(4), MediaTime.FromSeconds(1.5));
        second.Name.Value = "Caption";
        second.ZIndex.Value = 1;
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new FakeLiveBinding(scene, recording.History)
        {
            SelectedElements = [first, second],
            EditorContextSnapshot = new LiveEditorContextSnapshot(
                MediaTime.FromSeconds(2.5), true, second.Id.Value, 1.5, 2, 9.5)
        };
        AgentSessionManager manager = TestSessions.CreateManager(
            LiveEditingSession.Create(binding, TestFonts.Manager));
        var tools = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<EditorContextResponse> result = tools.ReadEditorContext();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        EditorContextResponse value = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(value.Mode, Is.EqualTo("live"));
            Assert.That(value.SceneId, Is.EqualTo(scene.Id.Value.ToString()));
            Assert.That(value.SceneName, Is.EqualTo(scene.Name.Value));
            Assert.That(value.FrameWidth, Is.EqualTo(1920));
            Assert.That(value.FrameHeight, Is.EqualTo(1080));
            Assert.That(value.FrameRate, Is.EqualTo(30d).Within(1e-9));
            Assert.That(value.DurationSeconds, Is.EqualTo(8d).Within(1e-9));
            Assert.That(value.PlayheadSeconds, Is.EqualTo(2.5d).Within(1e-9));
            Assert.That(value.PlayheadFrame, Is.EqualTo(75));
            Assert.That(value.IsPlaying, Is.True);
            Assert.That(value.SelectedObjectId, Is.EqualTo(second.Id.Value.ToString()));
            Assert.That(value.TimelineScale, Is.EqualTo(1.5d).Within(1e-9));
            Assert.That(value.VisibleStartSeconds, Is.EqualTo(2d).Within(1e-9));
            Assert.That(value.VisibleEndSeconds, Is.EqualTo(9.5d).Within(1e-9));
            Assert.That(value.SelectedElementIds,
                Is.EqualTo(new[] { first.Id.Value.ToString(), second.Id.Value.ToString() }));
            Assert.That(value.SelectedElements, Has.Count.EqualTo(2));
            Assert.That(value.SelectedElements[0].Id, Is.EqualTo(first.Id.Value.ToString()));
            Assert.That(value.SelectedElements[0].Name, Is.EqualTo("Title"));
            Assert.That(value.SelectedElements[0].ZIndex, Is.EqualTo(3));
            Assert.That(value.SelectedElements[0].StartSeconds, Is.EqualTo(1d).Within(1e-9));
            Assert.That(value.SelectedElements[0].LengthSeconds, Is.EqualTo(2d).Within(1e-9));
            Assert.That(value.SelectedElements[1].Name, Is.EqualTo("Caption"));
            Assert.That(value.SelectedElements[1].ZIndex, Is.EqualTo(1));
            Assert.That(value.SelectedElements[1].StartSeconds, Is.EqualTo(4d).Within(1e-9));
            Assert.That(value.SelectedElements[1].LengthSeconds, Is.EqualTo(1.5d).Within(1e-9));
        });
    }

    [Test]
    public void Live_session_without_reported_context_degrades_to_empty_selection_and_null_playhead()
    {
        var scene = new Scene(640, 360, "Scene");
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new FakeLiveBinding(scene, recording.History);
        AgentSessionManager manager = TestSessions.CreateManager(
            LiveEditingSession.Create(binding, TestFonts.Manager));
        var tools = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<EditorContextResponse> result = tools.ReadEditorContext();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Mode, Is.EqualTo("live"));
            Assert.That(result.Value.PlayheadSeconds, Is.Null);
            Assert.That(result.Value.PlayheadFrame, Is.Null);
            Assert.That(result.Value.IsPlaying, Is.Null);
            Assert.That(result.Value.SelectedObjectId, Is.Null);
            Assert.That(result.Value.TimelineScale, Is.Null);
            Assert.That(result.Value.VisibleStartSeconds, Is.Null);
            Assert.That(result.Value.VisibleEndSeconds, Is.Null);
            Assert.That(result.Value.SelectedElementIds, Is.Empty);
            Assert.That(result.Value.SelectedElements, Is.Empty);
        });
    }

    [Test]
    public void File_session_reports_file_mode_with_empty_selection_and_null_playhead()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.Duration.Value = MediaTime.FromSeconds(8);
        TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        using var session = new AgentToolkitTestSession(scene);
        var tools = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<EditorContextResponse> result = tools.ReadEditorContext();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        EditorContextResponse value = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(value.Mode, Is.EqualTo("file"));
            Assert.That(value.SceneId, Is.EqualTo(scene.Id.Value.ToString()));
            Assert.That(value.SceneName, Is.EqualTo(scene.Name.Value));
            Assert.That(value.FrameWidth, Is.EqualTo(1920));
            Assert.That(value.FrameHeight, Is.EqualTo(1080));
            Assert.That(value.FrameRate, Is.EqualTo(30d).Within(1e-9));
            Assert.That(value.DurationSeconds, Is.EqualTo(8d).Within(1e-9));
            Assert.That(value.PlayheadSeconds, Is.Null);
            Assert.That(value.PlayheadFrame, Is.Null);
            Assert.That(value.IsPlaying, Is.Null);
            Assert.That(value.SelectedObjectId, Is.Null);
            Assert.That(value.TimelineScale, Is.Null);
            Assert.That(value.VisibleStartSeconds, Is.Null);
            Assert.That(value.VisibleEndSeconds, Is.Null);
            Assert.That(value.SelectedElementIds, Is.Empty);
            Assert.That(value.SelectedElements, Is.Empty);
        });
    }

    [Test]
    public void No_session_reports_no_active_editor_session()
    {
        var tools = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<EditorContextResponse> result = tools.ReadEditorContext();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.NoActiveEditorSession));
        });
    }
}
