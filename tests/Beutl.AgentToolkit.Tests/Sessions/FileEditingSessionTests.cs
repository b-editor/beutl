using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Sessions;

public sealed class FileEditingSessionTests
{
    [Test]
    public void Removing_and_reattaching_the_active_scene_resumes_tracking_once()
    {
        string project = Path.Combine(TestWorkspace.CreateDirectory(), "reattach.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(project, 640, 360, new Rational(30), TimeSpan.FromSeconds(3))
        );
        Scene scene = session.Scene;
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        session.History.Commit("Add clip");
        session.Save(true);

        session.Project.Items.Remove(scene);
        element.Name.Value = "Detached";
        Assert.That(session.History.HasPendingOperations, Is.False);
        session.Project.Items.Add(scene);
        session.Save(true);
        Assert.That(File.ReadAllText(element.Uri!.LocalPath), Does.Contain("Detached"));

        session.History.ExecuteInTransaction(() => element.Name.Value = "Reattached", "Rename");
        session.Save(true);
        Assert.That(File.ReadAllText(element.Uri.LocalPath), Does.Contain("Reattached"));
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(element.Name.Value, Is.EqualTo("Detached"));
    }

    [Test]
    public void Saving_tracks_inactive_scenes_without_adding_their_edits_to_the_active_history()
    {
        string project = Path.Combine(TestWorkspace.CreateDirectory(), "inactive.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(project, 640, 360, new Rational(30), TimeSpan.FromSeconds(3))
        );
        Scene second = ProjectOperations.AddScene(
            session.Project,
            new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(3), Name: "Other")
        );
        Element element = TestWorkspace.AddElement(second, MediaTime.Zero, MediaTime.FromSeconds(1));
        session.Save(true);

        element.Name.Value = "Inactive edit";
        session.Save(true);
        Assert.That(File.ReadAllText(element.Uri!.LocalPath), Does.Contain("Inactive edit"));
        Assert.That(session.History.HasPendingOperations, Is.False);

        session = source.OpenProject(project);
        Scene inactive = session.Project.Items.OfType<Scene>().Single(s => s != session.Scene);
        Element reopened = inactive.Children.Single();
        reopened.Name.Value = "After reopen";
        session.Save(true);
        Assert.That(File.ReadAllText(reopened.Uri!.LocalPath), Does.Contain("After reopen"));
    }

    [Test]
    public void Saving_after_undo_redo_and_scene_switch_writes_the_replayed_element()
    {
        string project = Path.Combine(TestWorkspace.CreateDirectory(), "replay.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(project, 640, 360, new Rational(30), TimeSpan.FromSeconds(3))
        );
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        element.Name.Value = "Before";
        session.Save(true);
        string path = element.Uri!.LocalPath;
        session.History.ExecuteInTransaction(() => element.Name.Value = "After", "Rename");
        session.Save(true);
        Assert.That(File.ReadAllText(path), Does.Contain("After"));
        Assert.That(session.History.Undo(), Is.True);
        session.Save(true);
        Assert.That(File.ReadAllText(path), Does.Contain("Before"));

        Assert.That(session.History.Redo(), Is.True);
        session.SetActiveScene(
            ProjectOperations.AddScene(
                session.Project,
                new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(3), Name: "Other")
            )
        );
        session.Save(true);
        Assert.That(File.ReadAllText(path), Does.Contain("After"));
    }

    [Test]
    public void Saving_an_edit_keeps_an_untouched_older_element_file_byte_for_byte()
    {
        string project = Path.Combine(TestWorkspace.CreateDirectory(), "older.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(project, 640, 360, new Rational(30), TimeSpan.FromSeconds(3))
        );
        var first = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1), "first.belm");
        var second = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(1),
            MediaTime.FromSeconds(1),
            "second.belm"
        );
        session.Save(true);
        string path = second.Uri!.LocalPath;
        var older = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        older.Remove("minAppVersion");
        string original = older.ToJsonString();
        File.WriteAllText(path, original);

        session = source.OpenProject(project);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        JsonObject desired = session.Documents.Read(session.Scene);
        desired["Elements"]!.AsArray().Single(e => e!["Id"]!.ToString() == first.Id.Value.ToString())!["Name"] =
            "Changed";
        var result = new EditTools(manager).ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        session.Save(true);
        Assert.That(File.ReadAllText(path), Is.EqualTo(original));
        Assert.That(File.ReadAllText(first.Uri!.LocalPath), Does.Contain("Changed"));
    }

    public sealed record KeyFrameWrapper(ICoreSerializable Frame);

    [SuppressResourceClassGeneration]
    public sealed class WrappedKeyFrameHolder : EngineObject
    {
        public WrappedKeyFrameHolder() => ScanProperties<WrappedKeyFrameHolder>();

        public IExpressionProperty<List<KeyFrameWrapper>> Frames { get; } =
            Property.CreateExpression<List<KeyFrameWrapper>>();
    }

    [TestCase("\"[Missing.Plugin]Missing.Namespace:MissingEasing\"", false)]
    [TestCase("null", false)]
    [TestCase("{\"X1\":\"invalid\"}", false)]
    [TestCase("\"[Missing.Plugin]Missing.Namespace:MissingEasing\"", true)]
    [TestCase("null", true)]
    [TestCase("{\"X1\":\"invalid\"}", true)]
    public void ApplyEdit_ExplicitLinearEasingRepairsRecoveredKeyframeAndUndoRestoresBytes(
        string easingJson,
        bool wrapped
    )
    {
        string root = TestWorkspace.CreateDirectory();
        string projectPath = Path.Combine(root, "demo.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(projectPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))
        );
        string elementPath = Path.Combine(Path.GetDirectoryName(session.Scene.Uri!.LocalPath)!, "clip.belm");
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 10 } });
        var shape = new RectShape();
        shape.Width.SetKeyFrameAnimation(animation);
        var element = new Element { Uri = new Uri(elementPath), Length = { Value = MediaTime.FromSeconds(1) } };
        var holder = new WrappedKeyFrameHolder();
        holder.Frames.Value = [new KeyFrameWrapper(new KeyFrame<float> { Value = { Value = 10 } })];
        element.AddObject(wrapped ? holder : shape);
        session.Scene.Children.Add(element);
        session.Save(skipConflictCheck: true);
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonNode GetFrame(JsonNode elementJson) =>
            wrapped
                ? elementJson["Objects"]![0]!["Frames"]![0]!["Frame"]!
                : elementJson["Objects"]![0]!["Animations"]!["Width"]!["KeyFrames"]![0]!;
        GetFrame(json)["Easing"] = JsonNode.Parse(easingJson);
        File.WriteAllText(elementPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);
        FileEditingSession recovered = source.OpenProject(projectPath);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);
        JsonObject desired = recovered.Documents.Read(recovered.Scene);
        desired["Elements"]![0]!["Name"] = "Unrelated edit";
        GetFrame(desired["Elements"]![0]!)["Value"] = 20;
        var unrelated = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        Assert.That(
            unrelated.IsSuccess,
            Is.False,
            "Saving would not write an edit that leaves the element unrepaired."
        );
        recovered.Save(skipConflictCheck: true);
        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));

        JsonObject patch = recovered.Documents.Read(recovered.Scene);
        GetFrame(patch["Elements"]![0]!)["Easing"] = TypeFormat.ToString(typeof(LinearEasing));
        var repaired = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        Assert.That(repaired.IsSuccess, Is.True, repaired.Error?.Message);
        recovered.Save(skipConflictCheck: true);
        Assert.That(File.ReadAllBytes(elementPath), Is.Not.EqualTo(originalBytes));
        EngineObject reopened = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath)).Objects.Single();
        IKeyFrame reopenedFrame = wrapped
            ? (KeyFrame<float>)((WrappedKeyFrameHolder)reopened).Frames.Value!.Single().Frame
            : ((KeyFrameAnimation<float>)((RectShape)reopened).Width.GetKeyFrameAnimation()!).KeyFrames.Single();
        Assert.That(reopenedFrame.Easing.Value, Is.TypeOf<LinearEasing>());
        Assert.That(recovered.History.Undo(), Is.True);
        recovered.Save(skipConflictCheck: true);
        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
    }

    [Test]
    public void SaveAs_disambiguates_sidecars_for_scenes_sharing_a_name()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        // A second scene sharing the seed scene's name ("demo") is what Save As must not collapse onto
        // the same <name>/<name>.scene sidecar.
        ProjectOperations.AddScene(
            session.Project,
            new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(2), Name: "demo")
        );

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        string[] sceneDirs = session
            .Project.Items.OfType<Scene>()
            .Select(s => Path.GetDirectoryName(s.Uri!.LocalPath)!)
            .ToArray();

        Assert.That(sceneDirs, Is.Unique);
    }

    // The palettes live beside the project file rather than in it, so Save As takes them along, and a copy saved
    // beside its source keeps palettes of its own.
    [Test]
    public void SaveAs_gives_the_copy_its_own_palettes()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );
        var palette = new ColorPalette("Brand", [new PaletteColor(0xFF3366FF)]);
        string sourcePalettes = ProjectColorPaletteFile.GetPath(Path.Combine(root, "demo.bep"));
        ProjectColorPaletteFile.Write(sourcePalettes, [palette]);

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        string copyPalettes = ProjectColorPaletteFile.GetPath(Path.Combine(root, "copy.bep"));
        Assert.Multiple(() =>
        {
            Assert.That(copyPalettes, Is.Not.EqualTo(sourcePalettes));
            Assert.That(ProjectColorPaletteFile.Read(copyPalettes, out _), Is.EqualTo(new[] { palette }));
            Assert.That(ProjectColorPaletteFile.Read(sourcePalettes, out _), Is.EqualTo(new[] { palette }));
        });
    }

    [Test]
    public void SaveAs_does_not_overwrite_existing_sidecar_file()
    {
        string root = TestWorkspace.CreateDirectory();
        string existingDir = Path.Combine(root, "copy", "demo");
        Directory.CreateDirectory(existingDir);
        string existingSidecar = Path.Combine(existingDir, "demo.scene");
        File.WriteAllText(existingSidecar, "existing sidecar");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        Scene scene = session.Project.Items.OfType<Scene>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existingSidecar), Is.EqualTo("existing sidecar"));
            Assert.That(scene.Uri!.LocalPath, Is.Not.EqualTo(existingSidecar));
            Assert.That(File.Exists(scene.Uri.LocalPath), Is.True);
            Assert.That(Path.GetFileName(Path.GetDirectoryName(scene.Uri.LocalPath)!), Is.EqualTo("demo-2"));
        });
    }

    [Test]
    public void SaveAs_keeps_element_sidecar_file_names()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        var element = new Element
        {
            Name = { Value = "clip" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "clip.belm")),
        };
        scene.Children.Add(element);
        session.Save(skipConflictCheck: true);
        string originalFileName = Path.GetFileName(element.Uri!.LocalPath);

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        // A recovered element's fallback identity is derived from the scene-relative sidecar path,
        // so Save As must not regenerate the file name.
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(element.Uri!.LocalPath), Is.EqualTo(originalFileName));
            Assert.That(
                Path.GetDirectoryName(element.Uri.LocalPath),
                Is.EqualTo(Path.GetDirectoryName(scene.Uri!.LocalPath))
            );
        });
    }

    [Test]
    public void SaveAs_keeps_element_sidecar_relative_subpaths()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        string relativePath = Path.Combine("sub", "clip.belm");
        var element = new Element
        {
            Name = { Value = "clip" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, relativePath)),
        };
        scene.Children.Add(element);
        session.Save(skipConflictCheck: true);

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        string newSceneDirectory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        Assert.That(Path.GetRelativePath(newSceneDirectory, element.Uri!.LocalPath), Is.EqualTo(relativePath));
    }

    [Test]
    public void SaveAs_keeps_element_sidecar_subpaths_starting_with_two_dots()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        string relativePath = Path.Combine("..assets", "clip.belm");
        var element = new Element
        {
            Name = { Value = "clip" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, relativePath)),
        };
        scene.Children.Add(element);
        session.Save(skipConflictCheck: true);

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        string newSceneDirectory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        Assert.That(Path.GetRelativePath(newSceneDirectory, element.Uri!.LocalPath), Is.EqualTo(relativePath));
    }

    [Test]
    public void SaveAs_uniquifies_escaping_same_named_recovered_sidecars()
    {
        string root = TestWorkspace.CreateDirectory();
        string projectPath = Path.Combine(root, "demo.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(projectPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(2), Name: "demo")
        );
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        string sceneDirectory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        string firstPath = Path.Combine(sceneDirectory, "first", "clip.belm");
        string secondPath = Path.Combine(sceneDirectory, "second", "clip.belm");
        scene.Children.Add(
            new Element
            {
                Name = { Value = "First" },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(firstPath),
            }
        );
        scene.Children.Add(
            new Element
            {
                Name = { Value = "Second" },
                Start = { Value = MediaTime.FromSeconds(1) },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(secondPath),
            }
        );
        session.Save(skipConflictCheck: true);

        byte[] firstBytes =
            "{\"$type\":\"[Missing]Example:First\",\"Id\":\"11111111-1111-1111-1111-111111111111\"}"u8.ToArray();
        byte[] secondBytes =
            "{\"$type\":\"[Missing]Example:Second\",\"Id\":\"22222222-2222-2222-2222-222222222222\"}"u8.ToArray();
        File.WriteAllBytes(firstPath, firstBytes);
        File.WriteAllBytes(secondPath, secondBytes);

        FileEditingSession recovered = source.OpenProject(projectPath);
        Scene recoveredScene = recovered.Project.Items.OfType<Scene>().Single();
        Element first = recoveredScene.Children.Single(element => element.Uri!.LocalPath == firstPath);
        Element second = recoveredScene.Children.Single(element => element.Uri!.LocalPath == secondPath);
        string firstOutsidePath = Path.Combine(root, "outside-first", "clip.belm");
        string secondOutsidePath = Path.Combine(root, "outside-second", "clip.belm");
        first.Uri = new Uri(firstOutsidePath);
        second.Uri = new Uri(secondOutsidePath);

        recovered.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(first.Uri!.LocalPath, Is.Not.EqualTo(second.Uri!.LocalPath));
            Assert.That(
                new[] { Path.GetFileName(first.Uri.LocalPath), Path.GetFileName(second.Uri.LocalPath) },
                Is.EquivalentTo(new[] { "clip.belm", "clip-2.belm" })
            );
            Assert.That(File.Exists(first.Uri.LocalPath), Is.True);
            Assert.That(File.Exists(second.Uri.LocalPath), Is.True);
            Assert.That(File.ReadAllBytes(first.Uri.LocalPath), Is.EqualTo(firstBytes));
            Assert.That(File.ReadAllBytes(second.Uri.LocalPath), Is.EqualTo(secondBytes));
        });
    }

    [Test]
    public void Failed_plain_save_restores_the_original_uri_state()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2)
            )
        );
        session.Save(skipConflictCheck: true);
        string projectPath = session.Project.Uri!.LocalPath;
        string[] originalSceneUris = session.Project.Items.OfType<Scene>().Select(s => s.Uri!.LocalPath).ToArray();

        // A directory occupying the project file path makes the final project write throw after
        // ProjectOperations.Save already normalized the sidecar URIs.
        File.Delete(projectPath);
        Directory.CreateDirectory(projectPath);

        Assert.Multiple(() =>
        {
            Assert.Catch(() => session.Save(skipConflictCheck: true));
            Assert.That(session.Project.Uri!.LocalPath, Is.EqualTo(projectPath));
            Assert.That(
                session.Project.Items.OfType<Scene>().Select(s => s.Uri!.LocalPath),
                Is.EqualTo(originalSceneUris)
            );
        });
    }

    [Test]
    public void Failed_save_as_restores_reinstated_suppression_state()
    {
        string root = TestWorkspace.CreateDirectory();
        string projectPath = Path.Combine(root, "demo.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(projectPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(2), Name: "demo")
        );
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        string elementPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "clip.belm");
        scene.Children.Add(
            new Element
            {
                Name = { Value = "clip" },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(elementPath),
                Objects = { new RectShape() },
            }
        );
        session.Save(skipConflictCheck: true);

        JsonObject elementJson = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        UnreadableEasing.AddTo(elementJson[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPath, elementJson.ToJsonString());
        byte[] malformedBytes = File.ReadAllBytes(elementPath);
        FileEditingSession recovered = source.OpenProject(projectPath);
        Element recoveredElement = recovered.Scene.Children.Single();
        JsonObject desired = recovered.Documents.Read(recovered.Scene);
        JsonObject repairedJson = CoreSerializer.SerializeToJsonObject(
            new RectShape { Name = { Value = "Repaired shape" } }
        );
        repairedJson.Remove(nameof(CoreObject.Id));
        desired["Elements"]!.AsArray()[0]!.AsObject()[nameof(Element.Objects)] = new JsonArray(repairedJson);
        new Reconciler(TestFonts.Manager).Apply(recovered, desired);
        CoreSerializer.StoreToUri(recovered.Scene, recovered.Scene.Uri!);
        byte[] repairedBytes = File.ReadAllBytes(elementPath);
        bool undone = recovered.History.Undo();

        string failedTarget = Path.Combine(root, "copy.bep");
        Directory.CreateDirectory(failedTarget);
        Assert.Catch(() => recovered.SaveAs(failedTarget, skipConflictCheck: true));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Project.Uri!.LocalPath, Is.EqualTo(projectPath));
            Assert.That(recoveredElement.Uri!.LocalPath, Is.EqualTo(elementPath));
            Assert.That(undone, Is.True);
            Assert.That(repairedBytes, Is.Not.EqualTo(malformedBytes));
        });

        recovered.Save(skipConflictCheck: true);

        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(malformedBytes));
    }

    private static readonly TestCaseData[] s_disposedSessionOperations =
    [
        new TestCaseData(
            (Action<FileEditingSession, string>)((session, _) => session.Save(skipConflictCheck: true))
        ).SetName("Save_on_a_disposed_session_throws_session_unavailable"),
        new TestCaseData(
            (Action<FileEditingSession, string>)(
                (session, root) => session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true)
            )
        ).SetName("SaveAs_on_a_disposed_session_throws_session_unavailable"),
        new TestCaseData((Action<FileEditingSession, string>)((session, _) => session.Invoke(() => { }))).SetName(
            "Invoke_after_dispose_reports_an_unavailable_session_not_an_internal_error"
        ),
    ];

    [TestCaseSource(nameof(s_disposedSessionOperations))]
    public void Operations_on_a_disposed_session_throw_session_unavailable(Action<FileEditingSession, string> operation)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2)
            )
        );

        session.Dispose();

        Assert.Throws<SessionUnavailableException>(() => operation(session, root));
    }

    [Test]
    public void Open_project_returns_the_session_created_for_the_requested_path()
    {
        string root = TestWorkspace.CreateDirectory();
        string pathA = Path.Combine(root, "a.bep");
        string pathB = Path.Combine(root, "b.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        TestWorkspace
            .CreateFileSession(
                source,
                new ProjectCreateOptions(pathA, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))
            )
            .Save(skipConflictCheck: true);
        TestWorkspace
            .CreateFileSession(
                source,
                new ProjectCreateOptions(pathB, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))
            )
            .Save(skipConflictCheck: true);

        for (int i = 0; i < 20; i++)
        {
            using var barrier = new Barrier(2);
            FileEditingSession? fromA = null;
            FileEditingSession? fromB = null;
            Task openA = Task.Run(() =>
            {
                barrier.SignalAndWait();
                fromA = source.OpenProject(pathA);
            });
            Task openB = Task.Run(() =>
            {
                barrier.SignalAndWait();
                fromB = source.OpenProject(pathB);
            });
            Task.WaitAll(openA, openB);

            Assert.Multiple(() =>
            {
                Assert.That(fromA!.Project.Uri!.LocalPath, Is.EqualTo(Path.GetFullPath(pathA)));
                Assert.That(fromB!.Project.Uri!.LocalPath, Is.EqualTo(Path.GetFullPath(pathB)));
            });
        }
    }

    [Test]
    public void Invoke_serializes_concurrent_dispatches()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        const int threadCount = 8;
        int concurrent = 0;
        int maxObserved = 0;
        using var start = new Barrier(threadCount);

        void Body()
        {
            start.SignalAndWait();
            session.Invoke(() =>
            {
                int now = Interlocked.Increment(ref concurrent);
                InterlockedMax(ref maxObserved, now);
                Thread.Sleep(5);
                Interlocked.Decrement(ref concurrent);
            });
        }

        Thread[] threads = [.. Enumerable.Range(0, threadCount).Select(_ => new Thread(Body))];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        // The reconciler runs its read/merge/write critical section inside a single Invoke, so the
        // file dispatcher must admit only one action at a time — parity with the live UI thread.
        Assert.That(maxObserved, Is.EqualTo(1));
    }

    [Test]
    public void Dispose_waits_for_an_in_flight_Invoke()
    {
        string root = TestWorkspace.CreateDirectory();
        // Not disposed via `using`: the test disposes the session itself and RecordingPipeline.Dispose is not idempotent.
        var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        Assert.That(OperationWaitsForInFlightInvoke(session, s => s.Dispose()), Is.True);
    }

    [Test]
    public void Save_waits_for_an_in_flight_Invoke()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        Assert.That(OperationWaitsForInFlightInvoke(session, s => s.Save(skipConflictCheck: true)), Is.True);
    }

    [Test]
    public void SaveAs_waits_for_an_in_flight_Invoke()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(2),
                Name: "demo"
            )
        );

        Assert.That(
            OperationWaitsForInFlightInvoke(session, s =>
                s.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true)
            ),
            Is.True
        );
    }

    // The operation takes the dispatch lock, so it can only finish after the in-flight Invoke released it.
    private static bool OperationWaitsForInFlightInvoke(
        FileEditingSession session,
        Action<FileEditingSession> operation
    )
    {
        using var inInvoke = new ManualResetEventSlim();
        using var releaseInvoke = new ManualResetEventSlim();
        bool invokeCompleted = false;
        bool operationSawCompletedInvoke = false;

        var invokeThread = new Thread(() =>
            session.Invoke(() =>
            {
                inInvoke.Set();
                releaseInvoke.Wait();
                Thread.Sleep(20);
                Volatile.Write(ref invokeCompleted, true);
            })
        );
        invokeThread.Start();
        inInvoke.Wait();

        var operationThread = new Thread(() =>
        {
            operation(session);
            operationSawCompletedInvoke = Volatile.Read(ref invokeCompleted);
        });
        operationThread.Start();

        releaseInvoke.Set();
        invokeThread.Join();
        operationThread.Join();
        return operationSawCompletedInvoke;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int prior = Interlocked.CompareExchange(ref target, value, current);
            if (prior == current)
            {
                break;
            }

            current = prior;
        }
    }
}
