using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Sessions;

// The editor's auto-save deletes the file of an element that left its scene, and the scene drops the exclusion that the
// removal left. A file session saves whole projects, so its save has to do the same (#5769): without it every rebuild of a
// scene leaves the old element files, and a scene file that excludes each of them, in the folder.
public sealed class DetachedElementFilesTests
{
    private const string ElementType = "[Beutl.ProjectSystem]:Element";

    // The stdio MCP host: a file session behind the session and edit tools.
    private sealed class StdioHost : IDisposable
    {
        private readonly FileSessionSource _source = new(TestFonts.Manager);

        public StdioHost()
        {
            Manager = new AgentSessionManager();
            Session = TestSessions.CreateSessionTools(_source, Manager);
            Edit = new EditTools(Manager);
        }

        public AgentSessionManager Manager { get; }

        public SessionTools Session { get; }

        public EditTools Edit { get; }

        public FileEditingSession Current => (FileEditingSession)Manager.CurrentSession!;

        public Scene Scene => Current.Scene;

        public string ProjectPath => Current.Project.Uri!.LocalPath;

        public string SceneDirectory => Path.GetDirectoryName(Scene.Uri!.LocalPath)!;

        public async Task CreateAsync(string projectPath, int durationSeconds = 120)
        {
            ToolResult<CreateProjectResponse> created = await Session.CreateProject(
                projectPath,
                640,
                360,
                30,
                TimeSpan.FromSeconds(durationSeconds).ToString("c")
            );
            Assert.That(created.IsSuccess, Is.True, created.Error?.Message);
        }

        public async Task OpenAsync(string projectPath)
        {
            ToolResult<OpenProjectResponse> opened = await Session.OpenProject(projectPath);
            Assert.That(opened.IsSuccess, Is.True, opened.Error?.Message);
        }

        public void ApplyPatch(JsonObject patch)
        {
            ToolResult<ApplyEditResponse> applied = Edit.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
            Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        }

        public void ApplyDesired(JsonObject desired)
        {
            ToolResult<ApplyEditResponse> applied = Edit.ApplyEdit(
                desired: desired,
                schemaVersion: SchemaVersion.Current
            );
            Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        }

        public void Save()
        {
            ToolResult<SaveProjectResponse> saved = Session.SaveProject(Current.SessionId);
            Assert.That(saved.IsSuccess, Is.True, saved.Error?.Message);
        }

        public void Dispose() => _source.Dispose();
    }

    private static JsonObject NewElement(string name, int startSeconds) =>
        new()
        {
            ["$type"] = ElementType,
            [nameof(CoreObject.Name)] = name,
            [nameof(Element.Start)] = TimeSpan.FromSeconds(startSeconds).ToString("c"),
            [nameof(Element.Length)] = TimeSpan.FromSeconds(1).ToString("c"),
        };

    private static JsonObject Insert(params JsonObject[] elements) =>
        new() { ["Elements"] = new JsonArray([.. elements]) };

    private static JsonObject Delete(Element element) =>
        new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject { [nameof(CoreObject.Id)] = element.Id.Value.ToString(), ["$delete"] = true }
            ),
        };

    private static string[] ElementFileNames(string sceneDirectory) =>
        [
            .. Directory
                .GetFiles(sceneDirectory, "*.belm", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Order()!,
        ];

    private static string[] FileNamesOf(IEnumerable<Element> elements) =>
        [.. elements.Select(element => Path.GetFileName(element.Uri!.LocalPath)).Order()];

    private static JsonObject ReadSceneElements(Scene scene) =>
        JsonNode.Parse(File.ReadAllText(scene.Uri!.LocalPath))!["Elements"]!.AsObject();

    private static string[] ReadExclusions(Scene scene) =>
        ReadSceneElements(scene)["Exclude"] switch
        {
            JsonArray array => [.. array.Select(item => item!.GetValue<string>())],
            JsonNode node => [node.GetValue<string>()],
            _ => [],
        };

    private static bool HasExclusions(Scene scene) => ReadExclusions(scene).Length > 0;

    private static Element AddElement(Scene scene, string name, int startSeconds, string? relativePath = null)
    {
        string sceneDirectory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(sceneDirectory, relativePath ?? $"{name}.belm")),
            Objects = { new RectShape() },
        };
        scene.Children.Add(element);
        return element;
    }

    private static FileEditingSession CreateSession(FileSessionSource source, string root) =>
        TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(120),
                Name: "demo"
            )
        );

    [Test]
    public async Task Save_project_deletes_the_file_of_an_element_a_patch_deleted()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");
        Assert.That(ElementFileNames(host.SceneDirectory), Is.EquivalentTo(FileNamesOf([first, second])));

        host.ApplyPatch(Delete(second));
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EqualTo(FileNamesOf([first])));
            Assert.That(
                HasExclusions(host.Scene),
                Is.False,
                "The scene no longer excludes the deleted element's file."
            );
        });

        await host.OpenAsync(host.ProjectPath);
        Assert.That(host.Scene.Children.Select(element => element.Name.Value), Is.EqualTo(new[] { "first" }));
    }

    [Test]
    public async Task Save_project_deletes_the_file_of_an_element_a_desired_document_left_out()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");

        JsonObject desired = host.Current.Documents.Read(host.Scene);
        JsonArray elements = (JsonArray)desired["Elements"]!;
        elements.Remove(elements.Single(element => element![nameof(CoreObject.Name)]!.GetValue<string>() == "second"));
        host.ApplyDesired(desired);
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EqualTo(FileNamesOf([first])));
            Assert.That(HasExclusions(host.Scene), Is.False);
        });

        await host.OpenAsync(host.ProjectPath);
        Assert.That(host.Scene.Children.Select(element => element.Name.Value), Is.EqualTo(new[] { "first" }));
    }

    // An agent that rebuilds a scene from a full desired document replaces every element on each rebuild.
    [Test]
    public async Task Rebuilding_a_scene_twice_leaves_only_the_files_of_the_live_elements()
    {
        const int Count = 88;
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"), durationSeconds: 300);

        for (int rebuild = 1; rebuild <= 2; rebuild++)
        {
            JsonObject desired = host.Current.Documents.Read(host.Scene);
            desired["Elements"] = new JsonArray([
                .. Enumerable
                    .Range(0, Count)
                    .Select(index => (JsonNode)NewElement($"rebuild {rebuild} element {index}", index)),
            ]);
            host.ApplyDesired(desired);
            host.Save();
        }

        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.Children, Has.Count.EqualTo(Count));
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EqualTo(FileNamesOf(host.Scene.Children)));
            Assert.That(HasExclusions(host.Scene), Is.False);
        });
    }

    // A rebuild that names the elements as before keeps their Ids (#5779), so it keeps their files: nothing is deleted at the
    // save and nothing is written beside them. Every save is checked, since the Id a rebuild without names mints can come
    // round again after two rebuilds.
    [Test]
    public async Task Rebuilding_a_scene_with_the_same_names_keeps_the_files_of_its_elements()
    {
        const int Count = 12;
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"), durationSeconds: 300);

        var saved = new List<string[]>();
        for (int rebuild = 1; rebuild <= 3; rebuild++)
        {
            JsonObject desired = host.Current.Documents.Read(host.Scene);
            desired["Elements"] = new JsonArray([
                .. Enumerable.Range(0, Count).Select(index => (JsonNode)NewElement($"element {index}", index)),
            ]);
            host.ApplyDesired(desired);
            host.Save();
            saved.Add(ElementFileNames(host.SceneDirectory));
        }

        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.Children, Has.Count.EqualTo(Count));
            Assert.That(saved[0], Has.Length.EqualTo(Count));
            Assert.That(saved[1], Is.EqualTo(saved[0]), "The files of the first build, and no others.");
            Assert.That(saved[2], Is.EqualTo(saved[0]));
            Assert.That(saved[2], Is.EqualTo(FileNamesOf(host.Scene.Children)));
            Assert.That(HasExclusions(host.Scene), Is.False);
        });

        // The scene reads its elements from the files in the order of their names, which are their Ids.
        await host.OpenAsync(host.ProjectPath);
        Assert.That(
            host.Scene.Children.Select(element => element.Name.Value),
            Is.EquivalentTo(Enumerable.Range(0, Count).Select(index => $"element {index}"))
        );
    }

    [Test]
    public async Task Save_project_does_not_fail_when_the_agent_already_removed_the_file()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");

        host.ApplyPatch(Delete(second));
        File.Delete(second.Uri!.LocalPath);
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EqualTo(FileNamesOf([first])));
            Assert.That(HasExclusions(host.Scene), Is.False);
        });
    }

    [Test]
    public void Save_does_not_fail_when_the_agent_removed_the_folder_of_the_file()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        AddElement(session.Scene, "kept", 0);
        Element nested = AddElement(session.Scene, "nested", 1, Path.Combine("sub", "nested.belm"));
        session.Save(skipConflictCheck: true);
        Assert.That(File.Exists(nested.Uri!.LocalPath), Is.True);

        session.Scene.Children.Remove(nested);
        Directory.Delete(Path.GetDirectoryName(nested.Uri.LocalPath)!, recursive: true);

        Assert.DoesNotThrow(() => session.Save(skipConflictCheck: true));
        Assert.That(HasExclusions(session.Scene), Is.False);
    }

    // The scene excludes a file it was told to leave out by hand. It never was an element of the project, so a save
    // that removes the files of elements that left leaves it, and the exclusion that keeps it out, alone.
    [Test]
    public async Task Save_project_keeps_a_file_that_was_never_an_element_of_the_project()
    {
        using var host = new StdioHost();
        string projectPath = Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep");
        await host.CreateAsync(projectPath);
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        string scenePath = host.Scene.Uri!.LocalPath;
        string stray = Path.Combine(host.SceneDirectory, "stray.belm");
        File.WriteAllText(stray, "{}");
        JsonNode sceneJson = JsonNode.Parse(File.ReadAllText(scenePath))!;
        sceneJson["Elements"]!.AsObject()["Exclude"] = "stray.belm";
        File.WriteAllText(scenePath, sceneJson.ToJsonString());
        await host.OpenAsync(projectPath);
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");

        host.ApplyPatch(Delete(second));
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(second.Uri!.LocalPath), Is.False, "The deleted element's file is removed.");
            Assert.That(File.Exists(stray), Is.True);
            Assert.That(ReadExclusions(host.Scene), Is.EqualTo(new[] { "stray.belm" }));
        });
    }

    // A file of the project outside the folder of the scene is not the scene's to delete.
    [Test]
    public void Save_keeps_the_file_of_a_removed_element_outside_the_folder_of_its_scene()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        Element inside = AddElement(session.Scene, "inside", 0);
        Element outside = AddElement(session.Scene, "outside", 1);
        string outsidePath = Path.Combine(root, "outside.belm");
        outside.Uri = new Uri(outsidePath);
        session.Save(skipConflictCheck: true);
        Assert.That(File.Exists(outsidePath), Is.True);
        Assert.That(File.Exists(inside.Uri!.LocalPath), Is.True);

        session.Scene.Children.Remove(inside);
        session.Scene.Children.Remove(outside);
        session.Save(skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(inside.Uri.LocalPath), Is.False, "The file inside the scene's folder is removed.");
            Assert.That(File.Exists(outsidePath), Is.True);
        });
    }

    // An undone removal brings the same element back; its file is not touched at all.
    [Test]
    public async Task Save_project_leaves_the_file_of_an_element_whose_removal_was_undone()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");
        var untouched = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(second.Uri!.LocalPath, untouched);

        host.ApplyPatch(Delete(second));
        Assert.That(host.Current.History.Undo(), Is.True);
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.Children, Has.Count.EqualTo(2));
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EquivalentTo(FileNamesOf([first, second])));
            Assert.That(
                File.GetLastWriteTimeUtc(second.Uri.LocalPath),
                Is.EqualTo(untouched),
                "The file was neither deleted nor written again."
            );
            Assert.That(HasExclusions(host.Scene), Is.False);
        });
    }

    // The editor writes the file of an element again when its removal is undone; so does the next save of a session.
    [Test]
    public async Task Undoing_a_removal_that_was_saved_brings_the_file_back_with_the_next_save()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");
        host.ApplyPatch(Delete(second));
        host.Save();
        Assert.That(File.Exists(second.Uri!.LocalPath), Is.False, "The saved removal deleted the file.");

        Assert.That(host.Current.History.Undo(), Is.True);
        host.Save();

        Assert.Multiple(() =>
        {
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EquivalentTo(FileNamesOf([first, second])));
            Assert.That(HasExclusions(host.Scene), Is.False);
        });

        await host.OpenAsync(host.ProjectPath);
        Assert.That(
            host.Scene.Children.Select(element => element.Name.Value),
            Is.EquivalentTo(new[] { "first", "second" })
        );
    }

    // Reading the scene from its files brings back an element that an unsaved edit removed, as another element with the
    // same Id on the same file. The file stays as it is.
    [Test]
    public async Task Save_project_leaves_the_file_of_an_element_that_reload_from_disk_brought_back()
    {
        using var host = new StdioHost();
        await host.CreateAsync(Path.Combine(TestWorkspace.CreateDirectory(), "demo.bep"));
        host.ApplyPatch(Insert(NewElement("first", 0), NewElement("second", 1)));
        host.Save();
        Element first = host.Scene.Children.Single(element => element.Name.Value == "first");
        Element second = host.Scene.Children.Single(element => element.Name.Value == "second");
        string secondPath = second.Uri!.LocalPath;
        var untouched = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(secondPath, untouched);

        host.ApplyPatch(Delete(second));
        Assert.That(host.Scene.Children.Select(element => element.Id.Value), Does.Not.Contain(second.Id.Value));
        ToolResult<ReloadFromDiskResponse> reloaded = host.Edit.ReloadFromDisk();
        Assert.That(reloaded.IsSuccess, Is.True, reloaded.Error?.Message);
        host.Save();

        Element[] children = [.. host.Scene.Children];
        Assert.Multiple(() =>
        {
            Assert.That(
                children.Select(element => element.Id.Value),
                Is.EquivalentTo(new[] { first.Id.Value, second.Id.Value })
            );
            Assert.That(ElementFileNames(host.SceneDirectory), Is.EqualTo(FileNamesOf(children)));
            Assert.That(
                File.GetLastWriteTimeUtc(secondPath),
                Is.EqualTo(untouched),
                "The file was neither deleted nor written again."
            );
            Assert.That(HasExclusions(host.Scene), Is.False);
        });
    }

    [Test]
    public void Save_deletes_the_file_of_an_element_removed_from_a_scene_added_in_the_session()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        Scene added = ProjectOperations.AddScene(
            session.Project,
            new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(10), Name: "second scene")
        );
        Element kept = AddElement(added, "kept", 0);
        Element removed = AddElement(added, "removed", 1);
        session.Save(skipConflictCheck: true);
        Assert.That(File.Exists(removed.Uri!.LocalPath), Is.True);

        added.Children.Remove(removed);
        session.Save(skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(removed.Uri.LocalPath), Is.False);
            Assert.That(File.Exists(kept.Uri!.LocalPath), Is.True);
            Assert.That(HasExclusions(added), Is.False);
        });
    }

    // Save As writes a copy. The project it was saved from keeps the files it had.
    [Test]
    public void Save_as_leaves_the_files_of_the_source_project_alone()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        Element removedBeforeCopy = AddElement(session.Scene, "removed before the copy", 0);
        Element removedAfterCopy = AddElement(session.Scene, "removed after the copy", 1);
        session.Save(skipConflictCheck: true);
        string sourceFile = removedBeforeCopy.Uri!.LocalPath;
        session.Scene.Children.Remove(removedBeforeCopy);

        session.SaveAs(Path.Combine(root, "copy.bep"), skipConflictCheck: true);

        string copiedFile = removedAfterCopy.Uri!.LocalPath;
        Assert.That(File.Exists(copiedFile), Is.True);
        session.Scene.Children.Remove(removedAfterCopy);
        session.Save(skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(
                File.Exists(sourceFile),
                Is.True,
                "The source project keeps the file of an element removed before the copy."
            );
            Assert.That(File.Exists(copiedFile), Is.False, "The copy is saved like any project.");
        });
    }

    // A file that cannot be deleted now does not fail the save, and the next save removes it.
    [Test]
    public void Save_removes_a_file_that_could_not_be_deleted_at_the_next_save()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Keeping a file from being deleted takes an ACL change on Windows.");
            return;
        }

        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        AddElement(session.Scene, "kept", 0);
        Element stuck = AddElement(session.Scene, "stuck", 1, Path.Combine("sub", "stuck.belm"));
        session.Save(skipConflictCheck: true);
        string folder = Path.GetDirectoryName(stuck.Uri!.LocalPath)!;
        UnixFileMode mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (TryCreateFile(Path.Combine(folder, "probe")))
                Assert.Ignore("This process can write to a folder it has no permission to write to.");
            session.Scene.Children.Remove(stuck);

            Assert.DoesNotThrow(() => session.Save(skipConflictCheck: true));
            Assert.That(File.Exists(stuck.Uri.LocalPath), Is.True, "The file could not be deleted.");
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        session.Save(skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(stuck.Uri.LocalPath), Is.False);
            Assert.That(HasExclusions(session.Scene), Is.False);
        });
    }

    // The last saved project still has the element, so a save that fails after deleting its file must put the file back:
    // the deletion rolls back with the writes, and the next save deletes the file again.
    [Test]
    public void A_save_that_fails_puts_the_deleted_file_back_and_the_next_save_deletes_it()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source, root);
        AddElement(session.Scene, "kept", 0);
        Element removed = AddElement(session.Scene, "removed", 1);
        session.Save(skipConflictCheck: true);
        string removedPath = removed.Uri!.LocalPath;
        string scenePath = session.Scene.Uri!.LocalPath;
        string savedScene = File.ReadAllText(scenePath);
        session.Scene.Children.Remove(removed);
        // A save leaves a file whose bytes did not change alone, so the scene changes too, for its file to be written.
        session.Scene.Duration.Value = MediaTime.FromSeconds(60);

        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path.EndsWith(".scene", StringComparison.Ordinal))
                    {
                        throw new IOException("The scene file cannot be written.");
                    }
                }
            )
        )
        {
            Assert.That(() => session.Save(skipConflictCheck: true), Throws.Exception);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(removedPath), Is.True, "The failed save put the deleted file back.");
            Assert.That(File.ReadAllText(scenePath), Is.EqualTo(savedScene));
        });

        session.Save(skipConflictCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(removedPath), Is.False);
            Assert.That(HasExclusions(session.Scene), Is.False);
        });
    }

    private static bool TryCreateFile(string path)
    {
        try
        {
            File.WriteAllText(path, string.Empty);
            File.Delete(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
