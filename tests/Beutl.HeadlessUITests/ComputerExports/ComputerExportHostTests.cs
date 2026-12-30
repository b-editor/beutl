using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.ComputerExports;

// A computer makes an export for another one that has sent it the project and its files.
[TestFixture]
public sealed class ComputerExportHostTests
{
    private const string Capability = RemoteComputerExportMethods.Capability;
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl-computer-export-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [AvaloniaTest]
    public async Task The_frames_are_the_same_as_here()
    {
        TestGpu.RequireAnyDevice();
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("frames-elsewhere", 96, 54, duration: MediaTime.FromSeconds(0.2));
        string projectFolder = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        ProjectFontChangeTests.WriteFont(Path.Combine(projectFolder, "resources", "fonts"));
        FontManager fonts = TestShell.FontManager.Fork();
        // Names that a URI has to escape, and outside the project.
        string picture = WritePicture("写真 100% #2.png", Colors.Lime), unused = WritePicture("later.png", Colors.Red);
        await AddAsync(editor, new SourceImage { Source = { Value = ImageSource.Open(picture) } }, 0);
        await AddAsync(editor, new TextBlock { Text = { Value = "II" }, FontFamily = { Value = ProjectFontChangeTests.Family }, Size = { Value = 40 } }, 1);
        await TestShell.AddElementAsync(
            editor, () => new SourceImage { Source = { Value = ImageSource.Open(unused) } }, MediaTime.FromSeconds(5), MediaTime.FromSeconds(1));
        scene.Duration.Value = MediaTime.FromSeconds(0.2);
        byte[] withoutFont = await ExportHereAsync(scene, encoder, fonts);
        fonts.LoadProjectFonts(project);
        byte[] here = await ExportHereAsync(scene, encoder, fonts);
        Assert.That(here, Is.Not.EqualTo(withoutFont), "the text is drawn in the font of the project");

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (ComputerExportPackage package, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, fonts);
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        // The media takes no more room once the export has ended.
        await UntilAsync(() => !Directory.EnumerateDirectories(studio.ExportsDirectory, "files", SearchOption.AllDirectories).Any());
        byte[] there = await ReceiveAsync(connection, export);
        Assert.That(there.AsSpan().SequenceEqual(here), Is.True);
        Assert.That(package.Files.Select(file => file.Source), Does.Contain(picture).And.Not.Contain(unused), "only what the range shows is sent");
        string text = System.Text.Encoding.UTF8.GetString(package.Project);
        Assert.That(text, Does.Not.Contain(Path.GetFileName(_folder)).And.Not.Contain(Path.GetFileName(BeutlHomeIsolation.CurrentHome)),
            "where the files are on this computer is not told");
    }

    // In the shape of the video, as in the queue of the other computer.
    [AvaloniaTest]
    public async Task The_list_of_exports_shows_a_picture_of_it()
    {
        TestGpu.RequireAnyDevice();
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("picture-elsewhere", 96, 54, duration: MediaTime.FromSeconds(0.2));
        await AddAsync(editor, new SourceImage { Source = { Value = ImageSource.Open(WritePicture("lime.png", Colors.Lime)) } }, 0);
        scene.Duration.Value = MediaTime.FromSeconds(0.2);
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager);
        await StartAsync(connection, start);

        await UntilAsync(() => encoder.Started == 1 && studio.Outputs.Single().Picture?.Value is not null);

        IRunningOutput output = studio.Outputs.Single();
        Assert.That(output.Picture!.Value!.Size, Is.EqualTo(new Avalonia.Size(96, 54)));
        release.SetResult();
        Assert.That((await WaitUntilEndedAsync(connection, start.Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        // What came of it stays for a day, and nothing shows it any more.
        await UntilAsync(() => output.Picture.Value is null);
    }

    // As between two systems that read the families of a font in different ways.
    [AvaloniaTest]
    public async Task A_text_finds_its_font_under_the_name_that_the_asking_computer_has_for_it()
    {
        TestGpu.RequireAnyDevice();
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("font-elsewhere", 96, 54, duration: MediaTime.FromSeconds(0.1));
        FontFamily family = ComputerExportPackageTests.WriteFont(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "resources", "fonts"));
        FontManager fonts = TestShell.FontManager.Fork();
        await AddAsync(editor, new TextBlock { Text = { Value = "II" }, FontFamily = { Value = family }, Size = { Value = 40 } }, 0);
        scene.Duration.Value = MediaTime.FromSeconds(0.1);
        byte[] withoutFont = await ExportHereAsync(scene, encoder, fonts);
        fonts.LoadProjectFonts(project);
        byte[] here = await ExportHereAsync(scene, encoder, fonts);
        Assert.That(here, Is.Not.EqualTo(withoutFont));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(
            connection, scene, encoder, fonts, change: text => text.Replace(family.Name, "Another Name"));
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);
    }

    [AvaloniaTest]
    public async Task The_sound_is_the_same_as_here()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("sound-elsewhere");
        byte[] here = await ExportHereAsync(scene, encoder, TestShell.FontManager, ".samples");
        Assert.That(here.Any(value => value != 0), Is.True);

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples");
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);
    }

    [AvaloniaTest]
    public async Task Only_the_range_is_exported()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("range-elsewhere");
        // Whole frames, as the export starts and ends with one.
        var range = new TimeRange(MediaTime.FromFrames(6, scene.GetFrameRate()), MediaTime.FromFrames(15, scene.GetFrameRate()));
        byte[] whole = await ExportHereAsync(scene, encoder, TestShell.FontManager, ".samples");
        (scene.Start.Value, scene.Duration.Value) = (range.Start, range.Duration);
        byte[] here = await ExportHereAsync(scene, encoder, TestShell.FontManager, ".samples");
        Assert.That(here, Has.Length.EqualTo(whole.Length / 2));
        (scene.Start.Value, scene.Duration.Value) = (MediaTime.Zero, MediaTime.FromSeconds(1));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples", range: range);
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);
    }

    // The scene inside shows the one around it again, which ends there.
    [AvaloniaTest]
    public async Task A_scene_in_a_scene_comes_along()
    {
        TestGpu.RequireAnyDevice();
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("around", 96, 54, duration: MediaTime.FromSeconds(0.1));
        string folder = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        var inside = new Scene(48, 54, "inside") { Uri = new Uri(Path.Combine(folder, "inside.scene")), Duration = { Value = MediaTime.FromSeconds(1) } };
        var element = new Element { Uri = new Uri(Path.Combine(folder, "inside.belm")), Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(new SourceImage { Source = { Value = ImageSource.Open(WritePicture("inside.png", Colors.Lime)) } });
        element.AddObject(Show(scene));
        inside.Children.Add(element);
        project.Items.Add(inside);
        byte[] without = await ExportHereAsync(scene, encoder, TestShell.FontManager);
        await AddAsync(editor, Show(inside), 0);
        scene.Duration.Value = MediaTime.FromSeconds(0.1);
        byte[] here = await ExportHereAsync(scene, encoder, TestShell.FontManager);
        Assert.That(here, Is.Not.EqualTo(without));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager);
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);

        static SceneDrawable Show(Scene scene) => new() { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(scene.Id.Value) } };
    }

    // Such as the pictures of an image sequence, whose names alone would not fit into a message.
    [AvaloniaTest]
    public async Task An_export_of_many_files_arrives_as_well()
    {
        const int count = 1500;
        var encoder = new FrameEncoder { PartCount = count };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(
            connection, await OpenSoundSceneAsync("many"), encoder, TestShell.FontManager, ".parts");

        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        string[] files = await ReceiveAllAsync(connection, export);
        Assert.That(files.Select(Path.GetFileName), Is.EqualTo(Enumerable.Range(0, count).Select(i => $"video_{i:0000}.parts")));
        Assert.That(files.Select(File.ReadAllText), Is.EqualTo(Enumerable.Range(0, count).Select(i => $"{i:0000}.parts")));
    }

    // The laptop is closed, or its Beutl, and comes back later.
    [AvaloniaTest]
    public async Task An_export_goes_on_without_the_computer_that_asked_for_it()
    {
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("goes-on");
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, scene, encoder);
        await UntilAsync(() => encoder.Started == 1);

        await laptop.StopAsync();
        release.SetResult();
        await UntilAsync(() => studio.Outputs.Count == 0);
        await laptop.StartAsync();
        await UntilAsync(() => laptop.Sees(studio));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);
        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That(await ReceiveAsync(connection, export), Is.Not.Empty);
    }

    [AvaloniaTest]
    public async Task What_came_of_an_export_is_there_after_the_other_computer_was_restarted()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("restarted");
        RemoteComputerExportStartParams done = await StartAsync(laptop, studio, scene, encoder);
        await UntilAsync(() => encoder.Started == 1 && studio.Outputs.Count == 0);
        encoder.Release = new TaskCompletionSource().Task;
        RemoteComputerExportStartParams running = await StartAsync(laptop, studio, scene, encoder);
        await UntilAsync(() => encoder.Started == 2);

        await RestartAsync(studio, laptop);

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExport export = await GetStatusAsync(connection, done.Id);
        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That(await ReceiveAsync(connection, export), Is.Not.Empty);
        Assert.That((await GetStatusAsync(connection, running.Id)).State, Is.EqualTo(RemoteComputerExportState.Stopped));
        Assert.That(studio.Outputs, Is.Empty);
    }

    // Without a record, as after a crash, nobody knows what it is.
    [AvaloniaTest]
    [TestCase(23, true)]
    [TestCase(25, false)]
    [TestCase(null, false)]
    public async Task What_came_of_an_export_is_there_for_a_day(int? hours, bool isThere)
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, await OpenSoundSceneAsync("left"), encoder);
        await UntilAsync(() => encoder.Started == 1 && studio.Outputs.Count == 0);

        await studio.StopAsync();
        string record = Directory.EnumerateFiles(studio.ExportsDirectory, "export.json", SearchOption.AllDirectories).Single();
        if (hours is { } age)
        {
            JsonNode json = JsonNode.Parse(File.ReadAllText(record))!;
            json["endedAt"] = DateTimeOffset.UtcNow.AddHours(-age);
            File.WriteAllText(record, json.ToJsonString());
        }
        else
        {
            File.Delete(record);
        }

        await studio.StartAsync();
        await UntilAsync(() => laptop.Sees(studio) && studio.Sees(laptop));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        if (isThere) Assert.That((await GetStatusAsync(connection, start.Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        else await AssertNotFoundAsync(connection, start.Id);
        Assert.That(Directory.EnumerateFileSystemEntries(studio.ExportsDirectory).Any(), Is.EqualTo(isThere));
    }

    [AvaloniaTest]
    public async Task Nobody_else_gets_it()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        LinkedComputer other = await all.StartAsync("Living room PC");
        await LinkedComputers.LinkAsync(other, studio);
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, await OpenSoundSceneAsync("private"), encoder);
        await using RemoteComputerConnection own = await laptop.ConnectAsync(studio), foreign = await other.ConnectAsync(studio);
        RemoteComputerExport export = await WaitUntilEndedAsync(own, start.Id);

        await AssertNotFoundAsync(foreign, start.Id);
        RemoteComputerException? refused = await Assert.ThrowsAsync<RemoteComputerException>(() => ReceiveAsync(foreign, export));
        Assert.That(refused!.Error, Is.EqualTo(RemoteComputerError.ContentsChanged), "it has the hash and still gets nothing");
        await RemoveAsync(foreign, start.Id);
        Assert.That(await ReceiveAsync(own, export), Is.Not.Empty);
    }

    [AvaloniaTest]
    public async Task They_run_one_after_the_other()
    {
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("queue");
        RemoteComputerExportStartParams[] starts =
        [
            await StartAsync(laptop, studio, scene, encoder), await StartAsync(laptop, studio, scene, encoder), await StartAsync(laptop, studio, scene, encoder),
        ];
        await UntilAsync(() => encoder.Started == 1 && studio.Outputs.Count == 3);
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        Assert.That((await GetStatusAsync(connection, starts[1].Id)).State, Is.EqualTo(RemoteComputerExportState.Waiting));
        Assert.That(studio.Outputs[1].Progress.Value.Stage, Is.EqualTo(OutputStage.Waiting));

        studio.Outputs[1].Stop();
        Assert.That((await GetStatusAsync(connection, starts[1].Id)).State, Is.EqualTo(RemoteComputerExportState.Stopped), "it does not wait for its turn");
        await UntilAsync(() => studio.Outputs.Count == 2);
        release.SetResult();

        Assert.That((await WaitUntilEndedAsync(connection, starts[0].Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        Assert.That((await WaitUntilEndedAsync(connection, starts[2].Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        Assert.That(encoder.Started, Is.EqualTo(2));
        await UntilAsync(() => studio.Outputs.Count == 0);
    }

    [AvaloniaTest]
    public async Task It_is_listed_with_the_computer_that_it_is_for_and_can_be_stopped()
    {
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        var news = new ConcurrentQueue<RemoteComputerExport>();
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio, (_, method, parameters) =>
        {
            if (method == RemoteComputerExportMethods.Changed) news.Enqueue(RemoteJson.FromElement<RemoteComputerExport>(parameters)!);
        });
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, await OpenSoundSceneAsync("listed"), encoder);
        await UntilAsync(() => encoder.Started == 1);

        IRunningOutput output = studio.Outputs.Single();
        using (var row = new Beutl.Editor.Components.OutputTab.ViewModels.RunningOutputViewModel(output))
        {
            Assert.That(row.Title, Is.EqualTo("video.samples"));
            Assert.That(row.Status.Value, Does.StartWith(string.Format(ExportStrings.FromComputer, "MacBook Air")));
        }

        Assert.That(output.DestinationFile, Is.Null);
        output.Stop();
        await UntilAsync(() => news.Any(export => export.State == RemoteComputerExportState.Stopped));
        Assert.That(news.Select(export => (export.Id, export.State)).Distinct(),
            Is.EqualTo(new[] { (start.Id, RemoteComputerExportState.Running), (start.Id, RemoteComputerExportState.Stopped) }));
        await UntilAsync(() => studio.Outputs.Count == 0);
    }

    [AvaloniaTest]
    public async Task Removing_an_export_stops_it_and_deletes_its_files([Values] bool ended)
    {
        var encoder = new FrameEncoder { Release = ended ? Task.CompletedTask : new TaskCompletionSource().Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, await OpenSoundSceneAsync("removed"), encoder);
        await UntilAsync(() => encoder.Started == 1 && (!ended || studio.Outputs.Count == 0));
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        Assert.That(Directory.EnumerateFileSystemEntries(studio.ExportsDirectory), Is.Not.Empty);

        await RemoveAsync(connection, start.Id);

        await AssertNotFoundAsync(connection, start.Id);
        Assert.That(Directory.EnumerateFileSystemEntries(studio.ExportsDirectory), Is.Empty);
        await UntilAsync(() => studio.Outputs.Count == 0);
    }

    // As on a drive that is full.
    [AvaloniaTest]
    public async Task Its_media_is_deleted_even_when_nothing_can_be_kept_of_it()
    {
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await StartAsync(laptop, studio, await OpenSoundSceneAsync("full"), encoder);
        await UntilAsync(() => encoder.Started == 1);
        string media = Directory.EnumerateDirectories(studio.ExportsDirectory, "files", SearchOption.AllDirectories).Single();
        // No file can be written where a folder is.
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(media)!, "export.json"));

        release.SetResult();

        await UntilAsync(() => studio.Outputs.Count == 0 && !Directory.Exists(media));
    }

    [AvaloniaTest]
    public async Task The_end_of_the_link_ends_the_export()
    {
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await StartAsync(laptop, studio, await OpenSoundSceneAsync("unlinked"), encoder);
        await UntilAsync(() => encoder.Started == 1);

        await studio.Host.UnlinkAsync(laptop.Key);

        await UntilAsync(() => studio.Outputs.Count == 0 && !Directory.EnumerateFileSystemEntries(studio.ExportsDirectory).Any());
        // It is told, and saves that.
        await UntilAsync(() => !laptop.Store.IsLinked(studio.Key));
    }

    // The session outlives the link for a moment, in which the news that the export has stopped would hide why.
    [AvaloniaTest]
    public async Task A_computer_that_is_not_linked_any_more_hears_that_and_not_that_the_export_stopped()
    {
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        var news = new ConcurrentQueue<RemoteComputerExport>();
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio, (_, method, parameters) =>
        {
            if (method == RemoteComputerExportMethods.Changed) news.Enqueue(RemoteJson.FromElement<RemoteComputerExport>(parameters)!);
        });
        RemoteComputerExportStartParams start = await StartAsync(laptop, studio, await OpenSoundSceneAsync("session"), encoder);
        await UntilAsync(() => encoder.Started == 1);

        // Leaves the session open, which the host would end next.
        studio.Store.Unlink(laptop.Key.Value, tell: true);
        await UntilAsync(() => studio.Outputs.Count == 0 && !Directory.EnumerateFileSystemEntries(studio.ExportsDirectory).Any());

        RemoteComputerException? error = await Assert.ThrowsAsync<RemoteComputerException>(() => GetStatusAsync(connection, start.Id));
        Assert.That(error!.Error, Is.EqualTo(RemoteComputerError.NotLinked));
        // The host doesn't have this job either, which it would name to a linked computer.
        var unknown = new RemoteComputerExportStartParams(Guid.NewGuid(), start.Job with { Sha256 = new string('0', 64) });
        error = await Assert.ThrowsAsync<RemoteComputerException>(() => StartAsync(connection, unknown));
        Assert.That(error!.Error, Is.EqualTo(RemoteComputerError.NotLinked));
        // All that was told before the answer is here.
        Assert.That(news.Select(export => export.State), Does.Not.Contain(RemoteComputerExportState.Stopped));
    }

    // As when the answer was lost.
    [AvaloniaTest]
    public async Task The_same_request_again_changes_nothing()
    {
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("again");
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples");

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => StartAsync(connection, start)));
        await UntilAsync(() => encoder.Started == 1);
        release.SetResult();
        Assert.That((await WaitUntilEndedAsync(connection, start.Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        Assert.That((await StartAsync(connection, start)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        Assert.That(encoder.Started, Is.EqualTo(1));

        // Another project under the same ID, as when an entry of the queue is exported again.
        scene.Duration.Value = MediaTime.FromSeconds(0.5);
        (_, RemoteComputerExportStartParams changed) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples");
        await StartAsync(connection, changed with { Id = start.Id });
        Assert.That((await WaitUntilEndedAsync(connection, start.Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
        Assert.That(encoder.Started, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task One_that_failed_starts_over()
    {
        var encoder = new FrameEncoder { Failure = new InvalidOperationException("The encoder is broken.") };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, await OpenSoundSceneAsync("failed"), encoder, TestShell.FontManager, ".samples");
        await StartAsync(connection, start);
        RemoteComputerExport failed = await WaitUntilEndedAsync(connection, start.Id);
        Assert.That(failed.State, Is.EqualTo(RemoteComputerExportState.Failed));
        Assert.That(failed.Problem, Is.EqualTo(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Other, Message: "The encoder is broken.")));

        encoder.Failure = null;
        await StartAsync(connection, start);
        Assert.That((await WaitUntilEndedAsync(connection, start.Id)).State, Is.EqualTo(RemoteComputerExportState.Completed));
    }

    [AvaloniaTest]
    public async Task Files_that_are_not_there_are_named()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, await OpenSoundSceneAsync("lost"), encoder, TestShell.FontManager, ".samples");
        RemoteComputerExportJob job = ReadJob(studio, start.Job);
        foreach (RemoteComputerExportFile file in job.Files) File.Delete(studio.Contents.GetPath(file.Content));

        RemoteRpcException? error = await Assert.ThrowsAsync<RemoteRpcException>(() => StartAsync(connection, start));

        Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.ContentsChanged));
        Assert.That(RemoteJson.FromElement<RemoteContentsChanged>(error.ErrorData)!.Contents, Is.EquivalentTo(job.Files.Select(file => file.Content.Sha256).Distinct()));
        await AssertNotFoundAsync(connection, start.Id);
    }

    // It is left out here as well.
    [AvaloniaTest]
    public async Task What_the_other_computer_cannot_read_either_is_no_obstacle()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        Scene scene = await OpenSoundSceneAsync("unknown-to-both");
        scene.Children.Single().AddObject(new FallbackDrawable
        {
            Json = new System.Text.Json.Nodes.JsonObject { ["$type"] = "[Karaoke]Karaoke:Caption", ["Id"] = Guid.NewGuid() },
            Reason = FallbackReason.TypeNotFound,
        });
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples");

        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
    }

    // The video would come out different, and nobody would be told.
    [AvaloniaTest]
    public async Task A_project_that_cannot_be_read_as_it_is_is_refused([Values("type", "value", "file", "version")] string what)
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        const string type = "[Karaoke]Karaoke:Caption", sound = "[Beutl.Engine]Beutl.Audio:SourceSound";
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, await OpenSoundSceneAsync("unreadable"), encoder, TestShell.FontManager, ".samples",
            project => what switch
            {
                "version" => project.Replace($"\"minAppVersion\":\"{FileFormat.Floor}\"", "\"minAppVersion\":\"99.0.0\""),
                "value" => project.Replace("\"Speed\":100", "\"Speed\":{}"),
                // It is there, and is not one that was sent.
                "file" => project.Replace("beutl-media:export/media/0.wav", new Uri(Path.Combine(_folder, "sound.wav")).AbsoluteUri),
                _ => project.Replace(sound, type),
            });

        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Failed));
        Assert.That(export.Problem!.Kind, Is.EqualTo(what switch
        {
            "type" => RemoteComputerExportProblemKind.Types,
            "version" => RemoteComputerExportProblemKind.Outdated,
            "file" => RemoteComputerExportProblemKind.Media,
            _ => RemoteComputerExportProblemKind.Other,
        }), Describe(export));
        if (what == "type") Assert.That(export.Problem.Names, Is.EqualTo(new[] { type }));
        if (what == "file") Assert.That(export.Problem.Names, Is.EqualTo(new[] { "sound.wav" }));
        if (what == "value") Assert.That(export.Problem.Message, Does.StartWith(sound + ": "));
        Assert.That(encoder.Started, Is.Zero);
    }

    // The other system can lack a codec.
    [AvaloniaTest]
    public async Task A_file_that_only_opens_here_is_named()
    {
        TestShell.EnsureDecoder<Beutl.Media.Wave.WaveDecoderInfo>();
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        studio.Decoders = new Beutl.Media.Decoding.DecoderRegistry(new Beutl.Configuration.ExtensionConfig());
        await RestartAsync(studio, laptop);
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        (ComputerExportPackage package, RemoteComputerExportStartParams start) = await SendAsync(
            connection, await OpenSoundSceneAsync("codec"), encoder, TestShell.FontManager, ".samples");

        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.Problem?.Kind, Is.EqualTo(RemoteComputerExportProblemKind.Media), Describe(export));
        Assert.That(export.Problem!.Names, Is.EqualTo(new[] { package.Files.Single(file => file.Streams is not null).Path }));
    }

    [TestCase("../outside.txt")]
    [TestCase("a/../../outside.txt")]
    [TestCase("/outside.txt")]
    [TestCase("a//b")]
    public async Task A_path_that_leaves_the_folder_of_the_export_is_refused(string path)
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        string text = Path.Combine(_folder, "text"), description = Path.Combine(_folder, "job");
        File.WriteAllText(text, "text");
        RemoteContent content = await ContentHashes.ComputeAsync(text, CancellationToken.None);
        File.WriteAllBytes(description, JsonSerializer.SerializeToUtf8Bytes(new RemoteComputerExportJob(
            "video.samples", "project.bep", Guid.NewGuid(), [new RemoteComputerExportFile(path, content)],
            new RemoteComputerExportFormat(".samples", "")), RemoteJson.Options));
        RemoteContent job = await ContentHashes.ComputeAsync(description, CancellationToken.None);
        await connection.SendAsync([new RemoteContentFile(content, text), new RemoteContentFile(job, description)]).WaitAsync(TestLimits.Hang);

        RemoteComputerExport export = await StartAsync(connection, new RemoteComputerExportStartParams(Guid.NewGuid(), job));

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Failed));
        Assert.That(export.Problem!.Names, Is.EqualTo(new[] { path }));
        Assert.That(Directory.EnumerateFiles(studio.Directory, "outside.txt", SearchOption.AllDirectories), Is.Empty);
    }

    [AvaloniaTest]
    public async Task What_is_missing_is_known_before_anything_is_sent()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExportFormat format = ComputerExportFormats.Describe(encoder, encoder.CreateController("video.frames"));
        var needs = new RemoteComputerExportNeeds(FileFormat.Floor, [TypeFormat.ToString(typeof(TextBlock))], [], format);

        Assert.That(await CheckAsync(needs), Is.Empty);
        Assert.That((await CheckAsync(needs with { MinAppVersion = "99.0.0" })).Single().Kind, Is.EqualTo(RemoteComputerExportProblemKind.Outdated));
        RemoteComputerExportProblem types = (await CheckAsync(needs with { Types = ["[Karaoke]Karaoke:Caption", .. needs.Types] })).Single();
        Assert.That((types.Kind, types.Names!.Single()), Is.EqualTo((RemoteComputerExportProblemKind.Types, "[Karaoke]Karaoke:Caption")));
        Assert.That((await CheckAsync(needs with { Format = format with { FileType = ".unknown" } })).Single().Kind, Is.EqualTo(RemoteComputerExportProblemKind.Format));

        async Task<IReadOnlyList<RemoteComputerExportProblem>> CheckAsync(RemoteComputerExportNeeds asked)
            => (await connection.RequestAsync<RemoteComputerExportNeeds, RemoteComputerExportProblems>(
                Capability, RemoteComputerExportMethods.Check, asked).WaitAsync(TestLimits.Hang)).Problems;
    }

    [AvaloniaTest]
    public async Task FFmpeg_is_installed_for_the_other_computer()
    {
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync();
        await using LinkedComputers computers = all;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpeg = new ExportPanelNoticesTests.MissingFFmpeg(release.Task);
        studio.Components.Register(ffmpeg);
        var wanted = new RemoteComputerExportInstallParams(ComputerExportServices.FFmpegId);

        // The one that asked for it leaves, and the installation goes on. Another request waits for the same one.
        await using (RemoteComputerConnection connection = await laptop.ConnectAsync(studio))
        {
            _ = InstallAsync(connection, wanted);
            await UntilAsync(() => ffmpeg.Installations == 1);
        }

        await using RemoteComputerConnection next = await laptop.ConnectAsync(studio);
        Task<RemoteComputerExportInstallResult> again = InstallAsync(next, wanted);
        release.SetResult();

        Assert.That((await again).State, Is.EqualTo(RemoteComputerExportInstallState.Installed));
        Assert.That((await InstallAsync(next, wanted)).State, Is.EqualTo(RemoteComputerExportInstallState.Installed));
        Assert.That(ffmpeg.Installations, Is.EqualTo(1));
        Assert.That((await InstallAsync(next, new("something"))).State, Is.EqualTo(RemoteComputerExportInstallState.Failed));
    }

    [AvaloniaTest]
    public async Task An_extension_is_installed_from_the_package_that_was_sent()
    {
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync();
        await using LinkedComputers computers = all;
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        byte[]? package = null;
        studio.InstallExtension = async file =>
        {
            package = await File.ReadAllBytesAsync(file);
            return new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.OtherVersion, "1.1.0");
        };
        string sent = Path.Combine(_folder, "karaoke.nupkg");
        await File.WriteAllBytesAsync(sent, [1, 2, 3]);
        RemoteContent content = await ContentHashes.ComputeAsync(sent, CancellationToken.None);

        // Not before it is there.
        RemoteRpcException? error = await Assert.ThrowsAsync<RemoteRpcException>(() => InstallAsync(connection, new(Extension: content)));
        Assert.That((error!.Code, package), Is.EqualTo((RemoteErrorCodes.ContentsChanged, (byte[]?)null)));

        await connection.SendAsync([new RemoteContentFile(content, sent)]).WaitAsync(TestLimits.Hang);
        RemoteComputerExportInstallResult result = await InstallAsync(connection, new(Extension: content));
        Assert.That(result, Is.EqualTo(new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.OtherVersion, "1.1.0")));
        Assert.That(package, Is.EqualTo(new byte[] { 1, 2, 3 }));

        foreach (var wrong in new RemoteComputerExportInstallParams[] { new(), new("ffmpeg", content) })
        {
            error = await Assert.ThrowsAsync<RemoteRpcException>(() => InstallAsync(connection, wrong));
            Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        }
    }

    private static Task<RemoteComputerExportInstallResult> InstallAsync(RemoteComputerConnection connection, RemoteComputerExportInstallParams wanted)
        => connection.RequestAsync<RemoteComputerExportInstallParams, RemoteComputerExportInstallResult>(
            Capability, RemoteComputerExportMethods.Install, wanted).WaitAsync(TestLimits.Hang);

    // ---- a scene that the computer has itself

    [AvaloniaTest]
    public async Task A_scene_of_its_own_comes_out_as_when_it_is_exported_there()
    {
        TestGpu.RequireAnyDevice();
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("own-frames", 96, 54, duration: MediaTime.FromSeconds(0.2));
        ProjectFontChangeTests.WriteFont(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "resources", "fonts"));
        FontManager fonts = TestShell.FontManager.Fork();
        await AddAsync(editor, new SourceImage { Source = { Value = ImageSource.Open(WritePicture("lime.png", Colors.Lime)) } }, 0);
        await AddAsync(editor, new TextBlock { Text = { Value = "II" }, FontFamily = { Value = ProjectFontChangeTests.Family }, Size = { Value = 40 } }, 1);
        scene.Duration.Value = MediaTime.FromSeconds(0.2);
        byte[] withoutFont = await ExportHereAsync(scene, encoder, fonts);
        fonts.LoadProjectFonts(project);
        byte[] here = await ExportHereAsync(scene, encoder, fonts);
        Assert.That(here, Is.Not.EqualTo(withoutFont), "the text is drawn in the font of the project");

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExportSceneParams start = Describe(studio.Scenes.Add(scene), scene, encoder);
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);
    }

    // The one that asks counts from the start of the scene.
    [AvaloniaTest]
    public async Task Only_the_range_of_a_scene_of_its_own_is_exported()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("own-range");
        Rational rate = scene.GetFrameRate();
        (scene.Start.Value, scene.Duration.Value) = (MediaTime.FromFrames(9, rate), MediaTime.FromFrames(6, rate));
        byte[] here = await ExportHereAsync(scene, encoder, TestShell.FontManager, ".samples");
        (scene.Start.Value, scene.Duration.Value) = (MediaTime.FromFrames(3, rate), MediaTime.FromFrames(20, rate));

        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        var range = new RemoteComputerExportRange(MediaTime.FromFrames(6, rate).ToSeconds(), MediaTime.FromFrames(6, rate).ToSeconds());
        RemoteComputerExportSceneParams start = Describe(studio.Scenes.Add(scene, range), scene, encoder, ".samples");
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);

        Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        Assert.That((await ReceiveAsync(connection, export)).AsSpan().SequenceEqual(here), Is.True);
        Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromFrames(20, rate)), "the scene itself stays as it is");
    }

    // Its user, or an agent, goes on with it meanwhile.
    [AvaloniaTest]
    public async Task A_scene_of_its_own_is_exported_as_it_was_when_that_was_asked_for()
    {
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("own-edited");
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExportSceneParams first = Describe(studio.Scenes.Add(scene), scene, encoder, ".samples"), second = first with { Id = Guid.NewGuid() };
        await StartAsync(connection, first);
        await UntilAsync(() => encoder.Started == 1);
        // This one waits.
        await StartAsync(connection, second);

        scene.Children.Clear();
        release.SetResult();
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, second.Id);
        byte[] before = await ReceiveAsync(connection, export);
        Assert.That(before.Any(value => value != 0), Is.True);

        // The answer can have been lost, and the scene be gone by now.
        studio.Scenes.Remove(scene);
        await StartAsync(connection, second);
        Assert.That(encoder.Started, Is.EqualTo(2));
        studio.Scenes.Add(scene);
        // Asked for anew, the export is made only when the scene has changed.
        second = second with { Request = Guid.NewGuid() };
        await StartAsync(connection, second);
        export = await WaitUntilEndedAsync(connection, second.Id);
        Assert.That((await ReceiveAsync(connection, export)).All(value => value == 0), Is.True);
        Assert.That(encoder.Started, Is.EqualTo(3));
        await StartAsync(connection, second with { Request = Guid.NewGuid() });
        Assert.That(encoder.Started, Is.EqualTo(3));
    }

    // As when an agent makes the voice anew. The scene names the same file.
    [AvaloniaTest]
    public async Task A_scene_of_its_own_is_exported_anew_when_one_of_its_files_has_changed()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("own-file");
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExportSceneParams start = Describe(studio.Scenes.Add(scene), scene, encoder, ".samples");
        // The fingerprints of the media are made in the background, and say nothing new of the scene.
        await UntilAsync(() => scene.MediaFingerprints.Count > 0);
        await ExportAsync();
        scene.SetMediaFingerprints([]);
        await ExportAsync();
        Assert.That(encoder.Started, Is.EqualTo(1));

        WriteSound(Path.Combine(_folder, "sound.wav"), seconds: 2);
        await ExportAsync();
        Assert.That(encoder.Started, Is.EqualTo(2));

        async Task ExportAsync()
        {
            await StartAsync(connection, start with { Request = Guid.NewGuid() });
            RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);
            Assert.That(export.State, Is.EqualTo(RemoteComputerExportState.Completed), Describe(export));
        }
    }

    [AvaloniaTest]
    public async Task What_a_scene_of_its_own_lacks_is_named()
    {
        var encoder = new FrameEncoder();
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        Scene scene = await OpenSoundSceneAsync("own-missing");
        await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
        RemoteComputerExportSceneParams start = Describe(studio.Scenes.Add(scene), scene, encoder, ".samples");
        Assert.That(await CheckAsync(), Is.Empty);

        File.Delete(Path.Combine(_folder, "sound.wav"));

        RemoteComputerExportProblem problem = (await CheckAsync()).Single();
        Assert.That((problem.Kind, problem.Names!.Single()), Is.EqualTo((RemoteComputerExportProblemKind.Media, "sound.wav")));
        await StartAsync(connection, start);
        RemoteComputerExport export = await WaitUntilEndedAsync(connection, start.Id);
        Assert.That((export.Problem?.Kind, export.Problem?.Names?.Single()), Is.EqualTo((RemoteComputerExportProblemKind.Media, "sound.wav")), Describe(export));
        Assert.That(encoder.Started, Is.Zero);

        // One that is there and that no decoder opens would be silent.
        File.WriteAllText(Path.Combine(_folder, "sound.wav"), "No sound.");
        start = start with { Id = Guid.NewGuid() };
        await StartAsync(connection, start);
        export = await WaitUntilEndedAsync(connection, start.Id);
        Assert.That((export.Problem?.Kind, export.Problem?.Names?.Single()), Is.EqualTo((RemoteComputerExportProblemKind.Media, "sound.wav")), Describe(export));
        Assert.That(encoder.Started, Is.Zero);

        RemoteRpcException? error = await Assert.ThrowsAsync<RemoteRpcException>(
            () => StartAsync(connection, start with { Id = Guid.NewGuid(), Scene = start.Scene with { Scene = "/another.scene" } }));
        Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.ProjectNotFound));

        async Task<IReadOnlyList<RemoteComputerExportProblem>> CheckAsync()
            => (await connection.RequestAsync<RemoteComputerExportNeeds, RemoteComputerExportProblems>(
                RemoteComputerExportMethods.SceneCapability, RemoteComputerExportMethods.Check,
                new RemoteComputerExportNeeds(FileFormat.Floor, [], [], start.Format, start.Scene)).WaitAsync(TestLimits.Hang)).Problems;
    }

    private static RemoteComputerExportSceneParams Describe(RemoteComputerExportScene named, Scene scene, FrameEncoder encoder, string type = ".frames")
        => new(Guid.NewGuid(), Guid.NewGuid(), named, "video" + type, ComputerExportFormats.Describe(encoder, CreateController(scene, encoder, "export" + type)));

    private static Task<RemoteComputerExport> StartAsync(RemoteComputerConnection connection, RemoteComputerExportSceneParams start)
        => connection.RequestAsync<RemoteComputerExportSceneParams, RemoteComputerExport>(
            RemoteComputerExportMethods.SceneCapability, RemoteComputerExportMethods.StartScene, start).WaitAsync(TestLimits.Hang);

    // A phone that controls the desktop does not get to these methods.
    [Test]
    public void Only_a_linked_computer_may_ask()
    {
        var methods = new Beutl.Services.RemoteMethods();
        methods.AddForComputers<RemoteComputerExportParams, object?>(Capability, RemoteComputerExportMethods.Remove, (_, _, _) => Task.FromResult<object?>(null));
        Assert.That(methods.Capabilities, Is.Empty);
        Assert.That(methods.ComputerCapabilities, Is.EqualTo(new[] { Capability }));
    }

    private static async Task RestartAsync(LinkedComputer computer, LinkedComputer other)
    {
        await computer.StopAsync();
        await computer.StartAsync();
        await UntilAsync(() => other.Sees(computer) && computer.Sees(other));
    }

    private static async Task UntilAsync(Func<bool> condition)
        => Assert.That(await TestLimits.UntilAsync(condition), Is.True, "Timed out waiting for the condition.");

    // A second of a tone, which needs no graphics card to export.
    private async Task<Scene> OpenSoundSceneAsync(string name)
    {
        TestShell.EnsureDecoder<Beutl.Media.Wave.WaveDecoderInfo>();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name, duration: MediaTime.FromSeconds(1));
        await AddAsync(editor, new SourceSound { Source = { Value = OpenSound(WriteSound(Path.Combine(_folder, "sound.wav"))) } }, 0);
        return scene;
    }

    // Sends the scene and asks for its export, and then leaves.
    private async Task<RemoteComputerExportStartParams> StartAsync(LinkedComputer from, LinkedComputer to, Scene scene, FrameEncoder encoder)
    {
        await using RemoteComputerConnection connection = await from.ConnectAsync(to);
        (_, RemoteComputerExportStartParams start) = await SendAsync(connection, scene, encoder, TestShell.FontManager, ".samples");
        await StartAsync(connection, start);
        return start;
    }

    private static Task<RemoteComputerExport> StartAsync(RemoteComputerConnection connection, RemoteComputerExportStartParams start)
        => connection.RequestAsync<RemoteComputerExportStartParams, RemoteComputerExport>(Capability, RemoteComputerExportMethods.Start, start).WaitAsync(TestLimits.Hang);

    private static Task RemoveAsync(RemoteComputerConnection connection, Guid id)
        => connection.RequestAsync(Capability, RemoteComputerExportMethods.Remove, new RemoteComputerExportParams(id)).WaitAsync(TestLimits.Hang);

    private static Task<RemoteComputerExport> GetStatusAsync(RemoteComputerConnection connection, Guid id)
        => connection.RequestAsync<RemoteComputerExportParams, RemoteComputerExport>(
            Capability, RemoteComputerExportMethods.Status, new RemoteComputerExportParams(id)).WaitAsync(TestLimits.Hang);

    private static async Task AssertNotFoundAsync(RemoteComputerConnection connection, Guid id)
    {
        RemoteRpcException? error = await Assert.ThrowsAsync<RemoteRpcException>(() => GetStatusAsync(connection, id));
        Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.ExportNotFound));
    }

    private static RemoteComputerExportJob ReadJob(LinkedComputer computer, RemoteContent job)
        => JsonSerializer.Deserialize<RemoteComputerExportJob>(File.ReadAllBytes(computer.Contents.GetPath(job)), RemoteJson.Options)!;

    internal static SoundSource OpenSound(string file)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(file));
        return source;
    }

    private static Task AddAsync(EditViewModel editor, Beutl.Engine.EngineObject obj, int layer)
        => TestShell.AddElementAsync(editor, () => obj, MediaTime.Zero, MediaTime.FromSeconds(1), layer);

    private string WritePicture(string name, Color color)
    {
        string file = Path.Combine(_folder, name);
        using var bitmap = new SkiaSharp.SKBitmap(40, 30);
        bitmap.Erase(new SkiaSharp.SKColor(color.R, color.G, color.B));
        using FileStream stream = File.Create(file);
        bitmap.Encode(stream, SkiaSharp.SKEncodedImageFormat.Png, 100);
        return file;
    }

    // A tone.
    internal static string WriteSound(string file, int seconds = 1)
    {
        const int rate = 44100;
        int length = rate * seconds;
        using var writer = new BinaryWriter(File.Create(file));
        writer.Write("RIFF"u8);
        writer.Write(36 + length * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length * 2);
        for (int i = 0; i < length; i++) writer.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 10000));
        return file;
    }

    private static EncodingController CreateController(Scene scene, ControllableEncodingExtension encoder, string file)
    {
        EncodingController controller = encoder.CreateController(file);
        controller.VideoSettings.FrameRate.Value = scene.GetFrameRate();
        controller.VideoSettings.DestinationSize.Value = scene.FrameSize.Value;
        controller.AudioSettings.SampleRate.Value = scene.GetSampleRate();
        return controller;
    }

    private async Task<byte[]> ExportHereAsync(Scene scene, ControllableEncodingExtension encoder, FontManager fonts, string type = ".frames")
    {
        string file = Path.Combine(_folder, "here" + type);
        var export = new SceneExport(SceneSnapshot.Create(scene), encoder, file)
        {
            FrameRate = scene.GetFrameRate(),
            SampleRate = scene.GetSampleRate(),
        };
        await export.RunAsync(fonts, TestShell.Decoders, new OutputProgressTracker(), CancellationToken.None).WaitAsync(TestLimits.Hang);
        return File.ReadAllBytes(file);
    }

    // As the export panel does it: the scene is captured on the thread that owns it, and the rest is done on a worker. The project
    // and what tells of it can be changed before they are sent.
    private async Task<(ComputerExportPackage Package, RemoteComputerExportStartParams Start)> SendAsync(
        RemoteComputerConnection connection, Scene scene, ControllableEncodingExtension encoder, FontManager fonts, string type = ".frames",
        Func<string, string>? change = null, TimeRange? range = null)
    {
        RemoteComputerExportFormat format = ComputerExportFormats.Describe(encoder, CreateController(scene, encoder, "export" + type));
        SceneSnapshot.SceneCapture capture = SceneSnapshot.Capture(scene);
        return await Task.Run(async () =>
        {
            ComputerExportPackage package = ComputerExportPackage.Create(capture, range, format, fonts, FileFormat.Floor);
            string folder = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
            (RemoteContent job, IReadOnlyList<RemoteContentFile> files) = await package.PackAsync(
                folder, new ComputerExportSettings("video" + type, format, null, null, FrameFitMode.Letterbox, 1, null), TestShell.Decoders,
                new ContentHashes(null), CancellationToken.None);
            if (change is not null)
            {
                string projectFile = files[^2].Path, jobFile = files[^1].Path;
                await File.WriteAllTextAsync(projectFile, change(await File.ReadAllTextAsync(projectFile)));
                RemoteContent project = await ContentHashes.ComputeAsync(projectFile, CancellationToken.None);
                var description = JsonSerializer.Deserialize<RemoteComputerExportJob>(change(await File.ReadAllTextAsync(jobFile)), RemoteJson.Options)!;
                description = description with { Files = [.. description.Files.SkipLast(1), description.Files[^1] with { Content = project }] };
                await File.WriteAllBytesAsync(jobFile, JsonSerializer.SerializeToUtf8Bytes(description, RemoteJson.Options));
                job = await ContentHashes.ComputeAsync(jobFile, CancellationToken.None);
                files = [.. files.SkipLast(2), new RemoteContentFile(project, projectFile), new RemoteContentFile(job, jobFile)];
            }

            await connection.SendAsync(files);
            return (package, new RemoteComputerExportStartParams(Guid.NewGuid(), job));
        }).WaitAsync(TestLimits.Hang);
    }

    private static async Task<RemoteComputerExport> WaitUntilEndedAsync(RemoteComputerConnection connection, Guid id)
    {
        RemoteComputerExport? export = null;
        await TestLimits.UntilAsync(async () =>
        {
            export = await GetStatusAsync(connection, id);
            return export.State is not (RemoteComputerExportState.Waiting or RemoteComputerExportState.Running);
        });
        return export!;
    }

    private async Task<byte[]> ReceiveAsync(RemoteComputerConnection connection, RemoteComputerExport export)
        => File.ReadAllBytes((await ReceiveAllAsync(connection, export)).Single());

    private async Task<string[]> ReceiveAllAsync(RemoteComputerConnection connection, RemoteComputerExport export)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName, list = Path.Combine(folder, "results");
        await connection.ReceiveAsync([new RemoteContentFile(export.Results!, list)]).WaitAsync(TestLimits.Hang);
        RemoteComputerExportFile[] results =
            [.. JsonSerializer.Deserialize<RemoteComputerExportResults>(File.ReadAllBytes(list), RemoteJson.Options)!.Files];
        await connection.ReceiveAsync([.. results.Select(result => new RemoteContentFile(result.Content, Path.Combine(folder, result.Path)))])
            .WaitAsync(TestLimits.Hang);
        return [.. results.Select(result => Path.Combine(folder, result.Path))];
    }

    private static string Describe(RemoteComputerExport export) => JsonSerializer.Serialize(export, RemoteJson.Options);
}
