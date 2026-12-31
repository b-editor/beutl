using Avalonia.Headless.NUnit;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// A project that goes from the folder of one computer to that of another one.
[TestFixture]
public sealed class ProjectFilesTests
{
    private SyncedFolder _laptop = null!;
    private SyncedFolder _studio = null!;

    [SetUp]
    public void SetUp()
    {
        _laptop = new SyncedFolder();
        _studio = new SyncedFolder();
    }

    [TearDown]
    public void TearDown()
    {
        _laptop.Dispose();
        _studio.Dispose();
    }

    // Puts what the laptop has into a folder of the studio, with all of the files.
    private async Task<(string File, SyncedFiles Files, ProjectReading Sent)> CopyAsync(string project, SyncedFiles? known = null, string name = "copy")
    {
        ProjectReading reading = await _laptop.ReadAsync(project, known);
        string file = _studio.Get($"projects/{name}/{name}.bep");
        string version = _studio.Get("version.gz");
        await ProjectVersionFile.WriteAsync(version, reading.Version, CancellationToken.None);
        SyncedFiles files = await WriteAsync(
            file, await ProjectVersionFile.ReadAsync(version, CancellationToken.None), known ?? SyncedFiles.None, _studio);
        return (file, Receive(file, files, reading), reading);
    }

    private static async Task<SyncedFiles> WriteAsync(string file, RemoteComputerProjectVersion version, SyncedFiles known, SyncedFolder drive)
    {
        ProjectWriter writer = await ProjectWriter.PrepareAsync(file, version, known, drive.Services, CancellationToken.None);
        writer.Write();
        return writer.Files;
    }

    // Everything that the laptop has.
    private SyncedFiles Receive(string file, SyncedFiles files, ProjectReading reading)
    {
        var left = new Dictionary<string, RemoteContent>(files.Awaited);
        foreach (IGrouping<RemoteContent, string> places in files.Awaited.GroupBy(place => place.Value, place => place.Key))
        {
            if (!reading.Paths.TryGetValue(places.Key.Sha256, out string? source)) continue;
            string stored = ProjectWriter.GetStorePath(file, places.Key.Sha256);
            Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
            File.Copy(source, stored, overwrite: true);
            ProjectWriter.Place(file, places.Key, [.. places], _studio.Services);
            foreach (string place in places) left.Remove(place);
        }

        return files with { Awaited = left };
    }

    [AvaloniaTest]
    public async Task The_documents_of_a_project_without_files_elsewhere_are_the_same_files()
    {
        _laptop.WriteImage("projects/trip/resources/写真 #1 100%.png", SKColors.Red);
        string project = _laptop.CreateProject(
            "trip", SyncedFolder.CreateText("Hello"), SyncedFolder.CreateImage(_laptop.Get("projects/trip/resources/写真 #1 100%.png")));
        _laptop.Write("projects/trip/trip.palettes.json", "{\"Version\":1,\"Palettes\":[]}");

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Dictionary<string, string> before = SyncedFolder.ReadAll(project), after = SyncedFolder.ReadAll(file);
        before["copy.bep"] = before["trip.bep"];
        before["copy.palettes.json"] = before["trip.palettes.json"];
        before.Remove("trip.bep");
        before.Remove("trip.palettes.json");
        Assert.That(after, Is.EquivalentTo(before));
        Assert.That(files.Awaited, Is.Empty);
        Assert.That(sent.Version.Sources, Is.Empty);
        Assert.That(SyncedFolder.ReadImages(file), Is.EqualTo(new[] { _studio.Get("projects/copy/resources/写真 #1 100%.png") }));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    [AvaloniaTest]
    public async Task A_file_elsewhere_goes_into_the_folder_of_the_project_there_and_stays_where_it_is_here()
    {
        string photo = _laptop.WriteImage("pictures/海 #1 100%.png", SKColors.Blue);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo), SyncedFolder.CreateImage(photo));

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        string there = _studio.Get("projects/copy/resources/海 #1 100%.png");
        Assert.That(SyncedFolder.ReadImages(file), Is.EqualTo(new[] { there, there }));
        Assert.That(File.ReadAllBytes(there), Is.EqualTo(File.ReadAllBytes(photo)));
        Assert.That(sent.Version.Sources, Has.Count.EqualTo(1));
        // Read there, it is the same version, and the first computer finds its own file in it again.
        ProjectReading back = await _studio.ReadAsync(file, files);
        Assert.That(back.Contents, Is.EqualTo(sent.Contents));
        SyncedFiles own = await WriteAsync(project, back.Version, SyncedFiles.None with { Sources = sent.Sources }, _laptop);
        Assert.That(own.Awaited, Is.Empty);
        Assert.That(SyncedFolder.ReadImages(project), Is.EqualTo(new[] { photo, photo }));
    }

    // An agent can have written it like that.
    [AvaloniaTest]
    public async Task A_file_of_the_project_that_is_named_by_its_whole_path_is_found_there_too()
    {
        string photo = _laptop.WriteImage("projects/trip/resources/photo 1.png", SKColors.Blue);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo));
        string element = _laptop.Get("projects/trip/Main/0.belm");
        string text = File.ReadAllText(element);
        Assert.That(text, Does.Contain("\"../resources/photo%201.png\""));
        File.WriteAllText(element, text.Replace("../resources/photo%201.png", new Uri(photo).AbsoluteUri, StringComparison.Ordinal));

        (string file, _, _) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadImages(file), Is.EqualTo(new[] { _studio.Get("projects/copy/resources/photo 1.png") }));
        Assert.That(File.ReadAllText(_studio.Get("projects/copy/Main/0.belm")), Is.EqualTo(text));
    }

    [AvaloniaTest]
    public async Task A_name_that_Windows_does_not_allow_is_another_one_there()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("There is no such file on Windows.");
        string photo = _laptop.WriteImage("projects/trip/resources/10:30?.png", SKColors.Blue);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo));

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadImages(file), Is.EqualTo(new[] { _studio.Get("projects/copy/resources/1030.png") }));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    [AvaloniaTest]
    public async Task Files_elsewhere_with_one_name_do_not_take_each_others_place()
    {
        string first = _laptop.WriteImage("a/photo.png", SKColors.Red), second = _laptop.WriteImage("b/photo.png", SKColors.Green);
        _laptop.WriteImage("projects/trip/resources/photo.png", SKColors.Blue);
        string project = _laptop.CreateProject(
            "trip", SyncedFolder.CreateImage(first), SyncedFolder.CreateImage(second), SyncedFolder.CreateImage(_laptop.Get("projects/trip/resources/photo.png")));

        (string file, _, _) = await CopyAsync(project);

        string[] images = SyncedFolder.ReadImages(file);
        Assert.That(images.Select(File.ReadAllBytes), Is.EqualTo(SyncedFolder.ReadImages(project).Select(File.ReadAllBytes)));
        Assert.That(images[2], Is.EqualTo(_studio.Get("projects/copy/resources/photo.png")));
        Assert.That(images, Is.Unique);
    }

    [AvaloniaTest]
    public async Task A_file_that_is_still_to_come_keeps_its_place()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(_laptop.WriteImage("pictures/photo.png", SKColors.Red)));
        ProjectReading first = await _laptop.ReadAsync(project);
        string file = _studio.Get("projects/copy/copy.bep");
        SyncedFiles files = await WriteAsync(file, first.Version, SyncedFiles.None, _studio);
        SyncedFolder.Edit(project, scene => SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateImage(_laptop.WriteImage("other/photo.png", SKColors.Blue)), 1));

        files = await WriteAsync(file, (await _laptop.ReadAsync(project, SyncedFiles.None with { Sources = first.Sources })).Version, files, _studio);

        Assert.That(files.Awaited.Keys, Is.EquivalentTo(new[] { _studio.Get("projects/copy/resources/photo.png"), _studio.Get("projects/copy/resources/photo_1.png") }));
    }

    // Windows and macOS have one place for both.
    [AvaloniaTest]
    [Platform("Linux")]
    public async Task Files_whose_names_differ_only_in_case_do_not_take_each_others_place()
    {
        string project = _laptop.CreateProject(
            "trip", SyncedFolder.CreateImage(_laptop.WriteImage("projects/trip/resources/photo.PNG", SKColors.Red)),
            SyncedFolder.CreateImage(_laptop.WriteImage("projects/trip/resources/photo.png", SKColors.Blue)));

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        string[] pictures = SyncedFolder.ReadImages(file);
        Assert.That(pictures.Distinct(StringComparer.OrdinalIgnoreCase).Count(), Is.EqualTo(2));
        Assert.That(pictures.Select(File.ReadAllBytes), Is.EqualTo(SyncedFolder.ReadImages(project).Select(File.ReadAllBytes)));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    // Windows keeps others from a file unless everybody who has it open agrees.
    [AvaloniaTest]
    public async Task A_project_is_read_while_a_window_saves_it()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        ProjectReading before = await _laptop.ReadAsync(project);
        using FileStream document = Open("projects/trip/trip.bep"), element = Open("projects/trip/Main/0.belm");

        Assert.That((await _laptop.ReadAsync(project)).Contents, Is.EqualTo(before.Contents));
        Assert.That(ProjectReader.ReadId(project), Is.Not.Null);

        FileStream Open(string path) => new(_laptop.Get(path), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    }

    // Windows and macOS would keep only one of the two.
    [AvaloniaTest]
    [Platform("Linux")]
    public async Task Documents_whose_names_differ_only_in_case_keep_the_project_here()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        SyncedFolder.Edit(project, scene =>
        {
            SyncedFolder.AddElement(scene, "a.belm", SyncedFolder.CreateText("Two"), 1);
            SyncedFolder.AddElement(scene, "A.belm", SyncedFolder.CreateText("Three"), 2);
        });

        ProjectNotSyncableException error = (await Assert.CatchAsync<ProjectNotSyncableException>(() => _laptop.ReadAsync(project)))!;

        Assert.That(error.Reason, Is.EqualTo(ProjectNotSyncableReason.Name));
    }

    [AvaloniaTest]
    public async Task A_page_elsewhere_comes_with_its_folder()
    {
        string page = _laptop.Write("page/index.html", "<p>Hello</p>");
        _laptop.Write("page/css/style.css", "p {}");
        _laptop.Write("page/.git/config");
        string project = _laptop.CreateProject("trip", new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadAll(file).Keys.Where(path => path.StartsWith("resources/", StringComparison.Ordinal)),
            Is.EquivalentTo(new[] { "resources/index/index.html", "resources/index/css/style.css" }));
        Assert.That(File.ReadAllText(_studio.Get("projects/copy/Main/0.belm")), Does.Contain("\"../resources/index/index.html\""));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    [AvaloniaTest]
    public async Task A_page_elsewhere_does_not_get_into_a_folder_of_the_project()
    {
        string own = _laptop.Write("projects/trip/resources/index/index.html", "own"), page = _laptop.Write("page/index.html", "elsewhere");
        string project = _laptop.CreateProject(
            "trip", new HtmlClip { Source = { Value = HtmlSource.Open(own) } }, new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        (string file, _, _) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadAll(file).Where(path => path.Key.StartsWith("resources/", StringComparison.Ordinal)), Is.EquivalentTo(
            new Dictionary<string, string> { ["resources/index/index.html"] = "own", ["resources/index_1/index.html"] = "elsewhere" }));
    }

    // The page finds the file by its name.
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    [TestCase("page")]
    [TestCase("projects/trip/resources/site")]
    public async Task What_a_page_needs_keeps_a_name_that_Windows_does_not_allow(string folder)
    {
        string page = _laptop.Write($"{folder}/index.html", "<img src=\"a:b.svg\">");
        _laptop.Write($"{folder}/a:b.svg", "<svg/>");
        string project = _laptop.CreateProject("trip", new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadAll(file).Keys.Where(path => path.StartsWith("resources/", StringComparison.Ordinal)),
            Is.EquivalentTo(new[] { "resources/index/index.html", "resources/index/a:b.svg" }));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    [AvaloniaTest]
    public async Task What_a_page_elsewhere_comes_to_need_stays_apart_from_the_files_of_the_project()
    {
        string page = _laptop.Write("page/index.html", "<p>Hello</p>");
        string project = _laptop.CreateProject("trip", new HtmlClip { Source = { Value = HtmlSource.Open(page) } });
        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);
        _studio.Write("projects/copy/resources/style.css", "own");
        _laptop.Write("page/style.css", "p {}");

        SyncedFiles next = await WriteAsync(
            file, (await _laptop.ReadAsync(project, SyncedFiles.None with { Sources = sent.Sources })).Version, files, _studio);

        Assert.That(next.Awaited.Keys, Is.EqualTo(new[] { _studio.Get("projects/copy/resources/index/style.css") }));
    }

    // A project with a model that has a material, which has a texture.
    private string CreateModelProject()
    {
        string model = _laptop.Write("models/tree/triangle.obj", "mtllib surface.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl surface\nf 1 2 3\n");
        _laptop.Write("models/tree/surface.mtl", "newmtl surface\nmap_Kd ../textures/red.png\n");
        _laptop.WriteImage("models/textures/red.png", SKColors.Red);
        _laptop.WriteImage("models/textures/other.png", SKColors.Blue);
        var source = new ModelSource();
        source.ReadFrom(new Uri(model));
        var scene = new Scene3D();
        scene.Objects.Add(new Model3D { Source = { Value = source } });
        return _laptop.CreateProject("trip", scene);
    }

    [AvaloniaTest]
    public async Task A_model_elsewhere_comes_with_its_textures()
    {
        string project = CreateModelProject();

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadAll(file).Keys.Where(path => path.StartsWith("resources/", StringComparison.Ordinal)), Is.EquivalentTo(
            // The material that was made of the model reads the texture itself, too.
            new[] { "resources/triangle/tree/triangle.obj", "resources/triangle/tree/surface.mtl", "resources/triangle/textures/red.png", "resources/red.png" }));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    // The model itself stays as it is.
    [AvaloniaTest]
    public async Task Another_texture_of_a_material_comes_with_the_model()
    {
        string project = CreateModelProject();
        ProjectReading before = await _laptop.ReadAsync(project);
        _laptop.Write("models/tree/surface.mtl", "newmtl surface\nmap_Kd ../textures/other.png\n");

        ProjectReading after = await _laptop.ReadAsync(project, SyncedFiles.None with { Sources = before.Sources });

        string model = before.Sources.Single(source => source.Value.Path.EndsWith("triangle.obj", StringComparison.Ordinal)).Key;
        Assert.That(after.Version.Sources.Single(source => source.Id == model).Files.Select(file => file.Path),
            Is.EquivalentTo(new[] { "tree/triangle.obj", "tree/surface.mtl", "textures/other.png" }));
    }

    [AvaloniaTest]
    public async Task What_was_removed_from_the_project_goes_there_too()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateText("Two"), SyncedFolder.CreateText("Three"));
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        SyncedFolder.Edit(project, scene => scene.Children.Remove(scene.Children.Single(element => element.ZIndex.Value == 1)));

        (_, _, ProjectReading sent) = await CopyAsync(project, files);

        Assert.That(File.Exists(_studio.Get("projects/copy/Main/1.belm")), Is.False);
        Assert.That(SyncedFolder.ReadText(file), Is.EqualTo("One"));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));
    }

    // The scene of the other computer knows nothing of it, and would take it in.
    [AvaloniaTest]
    public async Task An_element_that_was_removed_there_earlier_does_not_come_back()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateText("Two"));
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        string left = _studio.Get("projects/copy/Main/left.belm");
        File.Copy(_studio.Get("projects/copy/Main/1.belm"), left);

        await CopyAsync(project, files);

        Assert.That(File.Exists(left), Is.False);
        Assert.That(File.Exists(_studio.Get("projects/copy/Main/1.belm")), Is.True);
        Assert.That(SyncedFolder.ReadText(file), Is.EqualTo("One"));
    }

    // Beutl leaves its file where it is, and has the scene leave it out.
    [AvaloniaTest]
    public async Task An_element_that_the_scene_leaves_out_is_no_part_of_the_project()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateText("Two"));
        string scene = _laptop.Get("projects/trip/Main/Main.scene");
        File.WriteAllText(scene, File.ReadAllText(scene).Replace("\"Include\": \"**/*.belm\"", "\"Include\": \"**/*.belm\",\n    \"Exclude\": \"1.belm\"", StringComparison.Ordinal));

        ProjectReading reading = await _laptop.ReadAsync(project);

        Assert.That(reading.Version.Documents.Select(document => document.Path), Is.EqualTo(new[] { "project.bep", "Main/Main.scene", "Main/0.belm" }));
        Assert.That(reading.Version.Files, Is.Empty);
        Assert.That(reading.Version.Sources, Is.Empty);
    }

    [AvaloniaTest]
    public async Task What_each_computer_writes_by_itself_is_no_change()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        string scene = _laptop.Get("projects/trip/Main/Main.scene");
        File.WriteAllText(scene, File.ReadAllText(scene).Replace("\"Elements\":", "\"MediaFingerprintFile\": \"media-fingerprints.json\",\n  \"Elements\":", StringComparison.Ordinal));
        string fingerprints = _laptop.Write("projects/trip/Main/media-fingerprints.json", "{\"Version\":1,\"Fingerprints\":{}}");
        ProjectReading before = await _laptop.ReadAsync(project);
        Assert.That(before.Version.Documents.Select(document => document.Path), Does.Contain("Main/media-fingerprints.json"));

        string text = File.ReadAllText(project);
        string version = SyncedFolder.ReadJson(project)["appVersion"]!.GetValue<string>();
        File.WriteAllText(project, text.Replace($"\"appVersion\": \"{version}\"", "\"appVersion\": \"9.9.9\"", StringComparison.Ordinal));
        File.WriteAllText(fingerprints, "{\"Version\":1,\"Fingerprints\":{\"a.png\":{\"Length\":1,\"Sha256\":\"00\"}}}");

        Assert.That(File.ReadAllText(project), Is.Not.EqualTo(text));
        Assert.That((await _laptop.ReadAsync(project)).Contents, Is.EqualTo(before.Contents));
    }

    [AvaloniaTest]
    public async Task Another_file_under_the_same_name_is_a_change()
    {
        string own = _laptop.WriteImage("projects/trip/resources/a.png", SKColors.Red), other = _laptop.WriteImage("pictures/b.png", SKColors.Red);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(own), SyncedFolder.CreateImage(other));
        ProjectReading first = await _laptop.ReadAsync(project);
        var known = SyncedFiles.None with { Sources = first.Sources };

        _laptop.WriteImage("projects/trip/resources/a.png", SKColors.Blue);
        ProjectReading second = await _laptop.ReadAsync(project, known);
        _laptop.WriteImage("pictures/b.png", SKColors.Blue);
        ProjectReading third = await _laptop.ReadAsync(project, known);

        Assert.That(new[] { first.Contents, second.Contents, third.Contents }, Is.Unique);
        Assert.That((await _laptop.ReadAsync(project, known)).Contents, Is.EqualTo(third.Contents));
    }

    // An earlier version of Beutl does not send them.
    [AvaloniaTest]
    public async Task Transcripts_go_along_and_stay_when_a_version_lacks_them()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        ProjectReading before = await _laptop.ReadAsync(project);
        // What somebody says can look like the name of a file.
        _laptop.WriteImage("projects/trip/transcripts/logo.png", SKColors.Red);
        const string Text = "{\"version\": 1, \"ranges\": [], \"words\": [{\"text\":\"logo.png\",\"start\":0,\"end\":1},{\"text\":\"beutl-sync:a/b.png\",\"start\":1,\"end\":2}]}";
        _laptop.Write("projects/trip/transcripts/0a.transcript.json", Text);
        _laptop.Write("projects/trip/transcripts/0b.transcript.json", "{\"words\": [");

        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        string copy = _studio.Get("projects/copy/transcripts/0a.transcript.json");
        Assert.That(File.ReadAllText(copy), Is.EqualTo(Text));
        Assert.That(sent.Contents, Is.Not.EqualTo(before.Contents));
        Assert.That(sent.Version.Files, Is.Empty);
        Assert.That(sent.Version.Documents.Count(document => document.Path.StartsWith("transcripts/", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That((await _studio.ReadAsync(file, files)).Contents, Is.EqualTo(sent.Contents));

        await WriteAsync(file, before.Version, files, _studio);
        Assert.That(File.Exists(copy), Is.True);
    }

    // It is the user's file, and other projects use it, too.
    [AvaloniaTest]
    public async Task A_changed_file_does_not_take_the_place_of_one_elsewhere()
    {
        string photo = _laptop.WriteImage("pictures/photo.png", SKColors.Red);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo));
        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);
        _studio.WriteImage("projects/copy/resources/photo.png", SKColors.Blue);
        ProjectReading back = await _studio.ReadAsync(file, files);
        byte[] before = File.ReadAllBytes(photo);

        SyncedFiles own = await WriteAsync(project, back.Version, SyncedFiles.None with { Sources = sent.Sources }, _laptop);

        Assert.That(own.Awaited.Keys, Is.EqualTo(new[] { _laptop.Get("projects/trip/resources/photo.png") }));
        Assert.That(File.ReadAllBytes(photo), Is.EqualTo(before));
        Assert.That(SyncedFolder.ReadImages(project), Is.EqualTo(new[] { _laptop.Get("projects/trip/resources/photo.png") }));
    }

    [AvaloniaTest]
    public async Task A_changed_texture_does_not_take_the_place_of_one_elsewhere_either()
    {
        string project = CreateModelProject();
        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);
        SyncedFiles known = SyncedFiles.None with { Sources = sent.Sources };
        SyncedFiles same = await WriteAsync(project, (await _studio.ReadAsync(file, files)).Version, known, _laptop);
        Assert.That(same.Awaited, Is.Empty);
        _studio.WriteImage("projects/copy/resources/triangle/textures/red.png", SKColors.Blue);
        byte[] before = File.ReadAllBytes(_laptop.Get("models/textures/red.png"));

        SyncedFiles own = await WriteAsync(project, (await _studio.ReadAsync(file, files)).Version, known, _laptop);

        Assert.That(own.Awaited.Keys, Is.EquivalentTo(new[] { "tree/triangle.obj", "tree/surface.mtl", "textures/red.png" }
            .Select(path => _laptop.Get($"projects/trip/resources/triangle/{path}"))));
        Assert.That(File.ReadAllBytes(_laptop.Get("models/textures/red.png")), Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task A_file_elsewhere_that_is_away_is_not_asked_for()
    {
        string photo = _laptop.WriteImage("drive/photo.png", SKColors.Red);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo));
        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);
        Directory.Move(_laptop.Get("drive"), _laptop.Get("away"));

        SyncedFiles own = await WriteAsync(
            project, (await _studio.ReadAsync(file, files)).Version, SyncedFiles.None with { Sources = sent.Sources }, _laptop);

        Assert.That(own.Awaited, Is.Empty);
        Assert.That(SyncedFolder.ReadImages(project), Is.EqualTo(new[] { photo }));
    }

    [AvaloniaTest]
    public async Task A_file_in_a_shared_media_folder_is_only_needed_where_it_is_missing()
    {
        string clip = _laptop.WriteImage("media/BGM/loops/夏 1.png", SKColors.Red);
        _laptop.Services.SharedFolders["BGM"] = _laptop.Get("media/BGM");
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(clip));
        string element = _laptop.Get("projects/trip/Main/0.belm");
        File.WriteAllText(element, File.ReadAllText(element).Replace("../../../media/BGM/loops/夏 1.png", "beutl-media:BGM/loops/%E5%A4%8F%201.png", StringComparison.Ordinal));

        (_, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);

        Assert.That(sent.Version.Sources, Is.Empty);
        Assert.That(sent.Version.Shared.Select(shared => shared.Path), Is.EqualTo(new[] { "BGM/loops/夏 1.png" }));
        Assert.That(File.ReadAllBytes(_studio.Get("shared/BGM/loops/夏 1.png")), Is.EqualTo(File.ReadAllBytes(clip)));
        Assert.That(File.ReadAllText(_studio.Get("projects/copy/Main/0.belm")), Is.EqualTo(File.ReadAllText(element)));

        // The other computer has a file of its own there by now.
        _studio.WriteImage("shared/BGM/loops/夏 1.png", SKColors.Blue);
        SyncedFiles again = await WriteAsync(_studio.Get("projects/copy/copy.bep"), sent.Version, files, _studio);
        Assert.That(again.Awaited, Is.Empty);
    }

    // The other computer can get it from there, and a folder with a part of it would be in the way.
    [AvaloniaTest]
    public async Task A_shared_media_folder_with_a_repository_is_left_to_it()
    {
        string clip = _laptop.WriteImage("media/BGM/a.png", SKColors.Red);
        _laptop.Services.SharedFolders["BGM"] = _laptop.Get("media/BGM");
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(clip));
        string element = _laptop.Get("projects/trip/Main/0.belm");
        File.WriteAllText(element, File.ReadAllText(element).Replace("../../../media/BGM/a.png", "beutl-media:BGM/a.png", StringComparison.Ordinal));
        File.WriteAllText(project, File.ReadAllText(project).Replace(
            "\"variables\": {},", "\"variables\": {},\n  \"sharedMediaFolders\": {\n    \"BGM\": \"https://example.com/bgm.git\"\n  },", StringComparison.Ordinal));

        Assert.That((await _laptop.ReadAsync(project)).Version.Shared, Is.Empty);
    }

    // The font is in the folder of the project, so that it is there on the computer that does not have it.
    [AvaloniaTest]
    public async Task What_the_user_has_collected_for_the_project_comes_along()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("Hello"));
        ProjectReading before = await _laptop.ReadAsync(project);
        ComputerExportPackageTests.WriteFont(_laptop.Get("projects/trip/resources/fonts"));
        _laptop.WriteImage("projects/trip/resources/downloads/later.png", SKColors.Red);
        _laptop.Write("projects/trip/resources/.hidden");
        _laptop.Write("projects/trip/export.mp4", "large");

        (string file, _, ProjectReading sent) = await CopyAsync(project);

        Assert.That(SyncedFolder.ReadAll(file).Keys, Does.Contain("resources/fonts/axes.ttf").And.Contain("resources/downloads/later.png")
            .And.Not.Contain("resources/.hidden").And.Not.Contain("export.mp4"));
        Assert.That(sent.Contents, Is.EqualTo(before.Contents), "Nobody uses it yet.");
    }

    // Everything next to it belongs to somebody else.
    [AvaloniaTest]
    public async Task Of_a_folder_that_a_project_shares_only_what_it_uses_comes_along()
    {
        string own = _laptop.CreateProject("trip", SyncedFolder.CreateText("Hello"));
        string project = _laptop.Get("projects/trip/other.bep");
        File.Copy(own, project);
        _laptop.WriteImage("projects/trip/resources/downloads/later.png", SKColors.Red);

        Assert.That((await _laptop.ReadAsync(project)).Version.Extras, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_scene_outside_the_folder_of_the_project_keeps_it_here()
    {
        string other = _laptop.CreateProject("other", SyncedFolder.CreateText("Hello"));
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("Hello"));
        File.WriteAllText(project, File.ReadAllText(project).Replace("\"Main/Main.scene\"", "\"../other/Main/Main.scene\"", StringComparison.Ordinal));

        ProjectNotSyncableException? exception = await Assert.CatchAsync<ProjectNotSyncableException>(() => _laptop.ReadAsync(project));

        Assert.That(exception!.File, Is.EqualTo(_laptop.Get("projects/other/Main/Main.scene")));
        Assert.That(other, Does.Exist);
    }

    [AvaloniaTest]
    public async Task A_document_with_the_marks_of_a_merge_keeps_the_project_here()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("Hello"));
        string element = _laptop.Get("projects/trip/Main/0.belm");
        File.WriteAllText(element, "<<<<<<< HEAD\n" + File.ReadAllText(element));

        ProjectNotSyncableException? exception = await Assert.CatchAsync<ProjectNotSyncableException>(() => _laptop.ReadAsync(project));

        Assert.That(exception!.File, Is.EqualTo(element));
    }

    // Somebody else can have made the project, and a scene can say that its elements are anywhere.
    [AvaloniaTest]
    public async Task Nothing_outside_the_folder_of_the_project_is_deleted_whatever_a_scene_says()
    {
        string other = _studio.CreateProject("other", SyncedFolder.CreateText("Mine"));
        string note = _studio.Write("projects/copy/Main/note.txt", "Mine");
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        string scene = _laptop.Get("projects/trip/Main/Main.scene");
        File.WriteAllText(scene, File.ReadAllText(scene).Replace(
            "\"Include\": \"**/*.belm\"", "\"Include\": [\"**/*.belm\", \"../../**/*.belm\", \"../../**/*.bep\", \"*.txt\"]", StringComparison.Ordinal));
        Dictionary<string, string> before = SyncedFolder.ReadAll(other);
        // The laptop has no such file, so it finds nothing wrong with it.
        ProjectReading reading = await _laptop.ReadAsync(project);

        await WriteAsync(_studio.Get("projects/copy/copy.bep"), reading.Version, SyncedFiles.None, _studio);

        Assert.That(SyncedFolder.ReadAll(other), Is.EquivalentTo(before));
        Assert.That(File.ReadAllText(note), Is.EqualTo("Mine"));
        Assert.That(_studio.Get("projects/copy/Main/0.belm"), Does.Exist);
    }

    // The laptop does not have the file that the document names, and the studio has something private there.
    [AvaloniaTest]
    public async Task A_file_that_only_a_document_from_elsewhere_names_is_not_given_away()
    {
        string secret = _studio.WriteImage("private/passport.png", SKColors.Red), chosen = _studio.WriteImage("pictures/mine.png", SKColors.Blue);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(secret));
        SyncedFolder.NameImage(_laptop.Get("projects/trip/Main/1.belm"), new Uri(secret).AbsoluteUri);
        File.Move(secret, _studio.Get("later.png"));
        (string file, SyncedFiles files, ProjectReading sent) = await CopyAsync(project);
        File.Move(_studio.Get("later.png"), secret);
        Assert.That(sent.Version.Sources, Is.Empty);
        Assert.That(files.Foreign, Does.Contain(secret));

        // The project still names it there, also after the user has added a picture of their own.
        SyncedFolder.Edit(file, scene => SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateImage(chosen), 5));
        ProjectReading back = await _studio.ReadAsync(file, files);

        Assert.That(SyncedFolder.ReadImages(file), Is.EqualTo(new[] { secret, chosen }));
        Assert.That(back.Version.Sources.SelectMany(source => source.Files).Select(part => part.Path), Is.EqualTo(new[] { "mine.png" }));
        Assert.That(back.Paths.Values, Does.Contain(chosen).And.Not.Contain(secret));
    }

    // Both computers call a folder the same, and only one of them has the file in it.
    [AvaloniaTest]
    public async Task A_file_in_a_shared_media_folder_that_only_a_document_from_elsewhere_names_is_not_given_away_either()
    {
        _studio.Services.SharedFolders["Private"] = _studio.Get("private");
        string secret = _studio.WriteImage("private/passport.png", SKColors.Red);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(_laptop.WriteImage("a.png", SKColors.Red)));
        SyncedFolder.NameImage(_laptop.Get("projects/trip/Main/1.belm"), "beutl-media:Private/passport.png");

        (string file, SyncedFiles files, _) = await CopyAsync(project);
        ProjectReading back = await _studio.ReadAsync(file, files);

        Assert.That(files.Foreign, Does.Contain(secret).And.Contain("beutl-media:Private/passport.png"));
        Assert.That(back.Version.Shared, Is.Empty);
        Assert.That(back.Paths.Values, Does.Not.Contain(secret));
        // The user has moved the folder since, and Beutl has named the file by its path.
        Directory.Move(_studio.Get("private"), _studio.Get("moved"));
        _studio.Services.SharedFolders["Private"] = _studio.Get("moved");
        Assert.That((await _studio.ReadAsync(file, files)).Version.Shared, Is.Empty);
        SyncedFolder.NameImage(_studio.Get("projects/copy/Main/1.belm"), new Uri(_studio.Get("moved/passport.png")).AbsoluteUri);
        Assert.That((await _studio.ReadAsync(file, files)).Version.Sources, Is.Empty);
        Assert.That((await _studio.ReadAsync(file)).Version.Sources, Has.Count.EqualTo(1));
    }

    // The document names it by the way that leads there from the folder of the project.
    [AvaloniaTest]
    public async Task A_project_that_was_moved_does_not_give_away_what_it_happens_to_name_now()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(_laptop.WriteImage("a.png", SKColors.Red)));
        SyncedFolder.NameImage(_laptop.Get("projects/trip/Main/0.belm"), "../../passport.png");
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        _studio.WriteImage("private/passport.png", SKColors.Red);
        string moved = _studio.Get("private/copy/copy.bep");
        Directory.Move(Path.GetDirectoryName(file)!, Path.GetDirectoryName(moved)!);

        ProjectReading back = await _studio.ReadAsync(moved, files);

        Assert.That(back.Version.Sources, Is.Empty);
        Assert.That((await _studio.ReadAsync(moved)).Version.Sources, Has.Count.EqualTo(1), "It would be one that the user has chosen.");
    }

    [AvaloniaTest]
    public async Task A_project_that_was_moved_to_a_file_that_it_must_not_give_away_still_does_not()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(_laptop.WriteImage("a.png", SKColors.Red)));
        string secret = _studio.Get("private/passport.png");
        SyncedFolder.NameImage(_laptop.Get("projects/trip/Main/0.belm"), new Uri(secret).AbsoluteUri);
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        Directory.Move(Path.GetDirectoryName(file)!, Path.GetDirectoryName(secret)!);
        _studio.WriteImage("private/passport.png", SKColors.Red);

        Assert.That((await _studio.ReadAsync(_studio.Get("private/copy.bep"), files)).Paths.Values, Does.Not.Contain(secret));
        Assert.That((await _studio.ReadAsync(_studio.Get("private/copy.bep"))).Paths.Values, Does.Contain(secret), "It would be one that the user has chosen.");
    }

    // One of the folders is in the other one, and only the outer one is somewhere else later.
    [AvaloniaTest]
    public async Task A_file_in_two_shared_media_folders_is_known_by_both()
    {
        _studio.Services.SharedFolders["All"] = _studio.Get("media");
        _studio.Services.SharedFolders["Private"] = _studio.Get("media/private");
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(_laptop.WriteImage("a.png", SKColors.Red)));
        SyncedFolder.NameImage(_laptop.Get("projects/trip/Main/0.belm"), "beutl-media:All/private/passport.png");
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        _studio.WriteImage("moved/private/passport.png", SKColors.Red);
        _studio.Services.SharedFolders["All"] = _studio.Get("moved");

        Assert.That((await _studio.ReadAsync(file, files)).Version.Shared, Is.Empty);
        Assert.That((await _studio.ReadAsync(file)).Version.Shared, Has.Count.EqualTo(1));
    }

    // The documents say that it is something else than what the version has.
    [AvaloniaTest]
    public async Task A_file_elsewhere_is_what_the_version_says_that_it_is()
    {
        RemoteComputerProjectVersion version = await NameAsync("other.png");

        await Assert.CatchAsync<InvalidDataException>(() => WriteAsync(_studio.Get("projects/copy/copy.bep"), version, SyncedFiles.None, _studio));

        Assert.That(_studio.Get("projects/copy/copy.bep"), Does.Not.Exist);
    }

    // Nobody would look through it for what it names.
    [AvaloniaTest]
    public async Task A_file_elsewhere_is_never_a_document()
    {
        RemoteComputerProjectVersion version = await NameAsync("photo.belm");

        SyncedFiles files = await WriteAsync(_studio.Get("projects/copy/copy.bep"), version, SyncedFiles.None, _studio);

        Assert.That(files.Sources, Is.Empty);
        Assert.That(files.Awaited, Is.Empty);
    }

    // A version whose documents have another name for the picture that is with it.
    private async Task<RemoteComputerProjectVersion> NameAsync(string name)
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(_laptop.WriteImage("pictures/photo.png", SKColors.Red)));
        RemoteComputerProjectVersion version = (await _laptop.ReadAsync(project)).Version;
        return version with { Documents = [.. version.Documents.Select(document => document with { Text = document.Text.Replace("/photo.png", $"/{name}", StringComparison.Ordinal) })] };
    }

    // A file of the project comes after the documents, and nobody looks through it for what it names.
    [AvaloniaTest]
    [TestCase("\"Main/Main.scene\"", "\"Main/Main.scene\",\n    \"Main/other.txt\"", "projects/copy/copy.bep")]
    [TestCase("\"Include\": \"**/*.belm\"", "\"Include\": \"**/*\"", "projects/copy/Main/Main.scene")]
    public async Task A_file_that_is_no_document_does_not_become_one(string before, string after, string document)
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        string secret = _studio.WriteImage("private/passport.png", SKColors.Red);
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        string text = File.ReadAllText(_studio.Get(document));
        Assert.That(text, Does.Contain(before));
        File.WriteAllText(_studio.Get(document), text.Replace(before, after, StringComparison.Ordinal));
        _studio.Write("projects/copy/Main/other.txt", File.ReadAllText(_studio.Get("projects/copy/Main/0.belm")).Replace("One", "../../../private/passport.png", StringComparison.Ordinal));

        ProjectReading? back = null;
        try
        {
            back = await _studio.ReadAsync(file, files);
        }
        catch (ProjectNotSyncableException ex)
        {
            Assert.That(ex.File, Does.EndWith("other.txt"));
        }

        Assert.That(back?.Paths.Values ?? [], Does.Not.Contain(secret));
    }

    // The drive of the laptop was away when the project was sent.
    [AvaloniaTest]
    public async Task A_file_that_the_user_has_chosen_goes_there_once_it_is_back()
    {
        string photo = _laptop.WriteImage("drive/photo.png", SKColors.Red);
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateImage(photo));
        Directory.Move(_laptop.Get("drive"), _laptop.Get("away"));
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        SyncedFiles own = await WriteAsync(project, (await _studio.ReadAsync(file, files)).Version, SyncedFiles.None, _laptop);
        Assert.That(own.Foreign, Is.Empty);

        Directory.Move(_laptop.Get("away"), _laptop.Get("drive"));

        Assert.That((await _laptop.ReadAsync(project, own)).Version.Sources.Single().Files.Single().Path, Is.EqualTo("photo.png"));
    }

    // Whatever a computer sends, it only ever writes into the folder of the project.
    [TestCase("../secret.belm")]
    [TestCase("/secret.belm")]
    [TestCase("a/../../secret.belm")]
    [TestCase("C:/secret.belm")]
    [TestCase("a\\..\\..\\secret.belm")]
    [TestCase(".git/config.json")]
    [TestCase("a/.beutl/x.json")]
    [TestCase(".git./config.json")]
    [TestCase("GIT~1/hooks/x.json")]
    [TestCase("... /x.json")]
    [TestCase("run.sh")]
    public async Task A_document_has_a_place_in_the_folder(string path)
    {
        string file = _studio.Get("version.gz");
        await ProjectVersionFile.WriteAsync(file, new RemoteComputerProjectVersion(
            "x", "2.0.0", [new RemoteComputerProjectDocument("project.bep", "{}"), new RemoteComputerProjectDocument(path, "{}")], [], [], [], [], []), CancellationToken.None);

        await Assert.CatchAsync<InvalidDataException>(() => ProjectVersionFile.ReadAsync(file, CancellationToken.None));
    }

    [TestCase("null")]
    [TestCase("{\"documents\":[null]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"},null]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"sources\":[{\"id\":\"a\",\"files\":[null]}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"[]\"}]}")]
    // Something that would become a document later, when nobody looks at what it names any more.
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"files\":[{\"path\":\"Main/x.belm\",\"content\":CONTENT}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"extras\":[{\"path\":\"Main/X.SCENE\",\"content\":CONTENT}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"sources\":[{\"id\":\"a\",\"files\":[{\"path\":\"x.belm. \",\"content\":CONTENT}]}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"shared\":[{\"path\":\"BGM/x.be?lm\",\"content\":CONTENT}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"}],\"fonts\":[{\"name\":\"x.belm\",\"families\":[],\"content\":CONTENT}]}")]
    [TestCase("{\"documents\":[{\"path\":\"project.bep\",\"text\":\"{}\"},{\"path\":\"a.scene\",\"text\":\"<<<\"}]}")]
    public async Task What_cannot_be_read_is_no_version(string json)
    {
        json = json.Replace("CONTENT", $"{{\"sha256\":\"{new string('0', 64)}\",\"size\":1}}", StringComparison.Ordinal);
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject version)
        {
            foreach (string name in new[] { "files", "sources", "extras", "shared", "fonts" }) version.TryAdd(name, new System.Text.Json.Nodes.JsonArray());
            version["name"] = "x";
            version["minAppVersion"] = "2.0.0";
            json = version.ToJsonString();
        }

        string file = _studio.Get("version.gz");
        await using (var zip = new System.IO.Compression.GZipStream(File.Create(file), System.IO.Compression.CompressionLevel.Fastest))
            await zip.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json));

        await Assert.CatchAsync<InvalidDataException>(() => ProjectVersionFile.ReadAsync(file, CancellationToken.None));
    }

    [AvaloniaTest]
    public async Task A_document_with_a_name_that_Windows_does_not_allow_keeps_the_project_here()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("There is no such file on Windows.");
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        Directory.Move(_laptop.Get("projects/trip/Main"), _laptop.Get("projects/trip/A?"));
        File.WriteAllText(project, File.ReadAllText(project).Replace("\"Main/Main.scene\"", "\"A%3F/Main.scene\"", StringComparison.Ordinal));

        ProjectNotSyncableException? exception = await Assert.CatchAsync<ProjectNotSyncableException>(() => _laptop.ReadAsync(project));

        Assert.That(exception!.File, Is.EqualTo(_laptop.Get("projects/trip/A?/Main.scene")));
    }

    // Several documents are written at the same time.
    [AvaloniaTest]
    public async Task When_a_document_has_no_folder_everything_stays_as_it_was()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"));
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        _studio.Write("projects/copy/Main/more", "This is a file.");
        Dictionary<string, string> before = SyncedFolder.ReadAll(file);
        SyncedFolder.Edit(project, scene =>
        {
            SyncedFolder.GetText(scene).Text.Value = "Changed";
            SyncedFolder.AddElement(scene, "more/new.belm", SyncedFolder.CreateText("Two"), 1);
        });

        await Assert.CatchAsync<IOException>(() => CopyAsync(project, files));

        Assert.That(SyncedFolder.ReadAll(file), Is.EquivalentTo(before));
    }

    [AvaloniaTest]
    public async Task When_a_document_cannot_be_written_everything_stays_as_it_was()
    {
        string project = _laptop.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateText("Two"));
        (string file, SyncedFiles files, _) = await CopyAsync(project);
        Dictionary<string, string> before = SyncedFolder.ReadAll(file);
        SyncedFolder.Edit(project, scene =>
        {
            SyncedFolder.GetText(scene).Text.Value = "Changed";
            scene.Children.Remove(scene.Children.Single(element => element.ZIndex.Value == 1));
            SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateText("Three"), 2);
        });

        using (Beutl.Serialization.StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
               {
                   if (step == Beutl.Serialization.StorageWriteStep.Replace && path.EndsWith("new.belm", StringComparison.Ordinal)) throw new IOException("The drive is gone.");
               }))
            await Assert.CatchAsync<IOException>(() => CopyAsync(project, files));

        Assert.That(SyncedFolder.ReadAll(file), Is.EquivalentTo(before));
    }
}
