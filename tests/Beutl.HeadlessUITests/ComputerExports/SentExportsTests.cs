using System.Net;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Wave;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.ComputerExports;

// The exports that another computer makes for this one, apart from the panel that asks for them.
[TestFixture, NonParallelizable]
public sealed class SentExportsTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl-sent-export-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [AvaloniaTest]
    public async Task The_files_of_a_sequence_are_put_side_by_side()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 3 };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "clip.parts"));
        (string file, long bytes) = await export.Completion.WaitAsync(TestLimits.Hang);

        string[] names = ["clip_0000.parts", "clip_0001.parts", "clip_0002.parts"];
        Assert.That(Directory.GetFiles(Destination).Select(Path.GetFileName), Is.EquivalentTo(names));
        Assert.That((file, bytes), Is.EqualTo((Path.Combine(Destination, names[0]), 30)));
        Assert.That(File.ReadAllText(Path.Combine(Destination, names[2])), Is.EqualTo("0002.parts"));
    }

    // An agent hears of its export itself, and the user did not wait for that one.
    [AvaloniaTest]
    public async Task The_user_is_told_of_one_that_no_queue_follows_unless_an_agent_asked_for_it()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);

        SentExportRequest ofAgent = (await CreateRequestAsync(studio, encoder, "agent.samples")) with { IsByAgent = true };
        await app.Exports.Start(ofAgent).Completion.WaitAsync(TestLimits.Hang);
        // It is forgotten after everybody was told.
        await HeadlessTestHelpers.WaitUntilAsync(() => app.Exports.Find(ofAgent.Output) is null, TestLimits.Hang, "The export of the agent did not end.");
        await app.Exports.Start(await CreateRequestAsync(studio, encoder, "user.samples")).Completion.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => !app.Told.IsEmpty, TestLimits.Hang, "Nothing was told.");

        Assert.That(app.Told, Is.EqualTo(new[] { "user.samples" }));
    }

    // What an agent asks for without consent to overwrite.
    [AvaloniaTest]
    [TestCase("clip.parts", "clip_0001.parts")]
    [TestCase("clip.samples", "clip.samples")]
    public async Task A_file_that_is_there_stays_when_nobody_allowed_to_replace_it(string requested, string existing)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 3 };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, requested);
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Combine(Destination, existing), "earlier");

        SentExport export = app.Exports.Start(request with { KeepsExistingFiles = true });
        SentExportException failure = (await Assert.CatchAsync<SentExportException>(() => export.Completion.WaitAsync(TestLimits.Hang)))!;

        Assert.That(failure.Detail, Is.EqualTo(Path.Combine(Destination, existing)));
        Assert.That(Directory.GetFiles(Destination).Select(path => $"{Path.GetFileName(path)}: {File.ReadAllText(path)}"), Is.EqualTo(new[] { $"{existing}: earlier" }));

        // Where nothing is, the file gets its name, and nothing else stays there.
        File.Delete(Path.Combine(Destination, existing));
        SentExport again = app.Exports.Start(request with { Output = Guid.NewGuid(), KeepsExistingFiles = true });
        (string file, _) = await again.Completion.WaitAsync(TestLimits.Hang);
        Assert.That(File.Exists(file), Is.True);
        Assert.That(Directory.GetFiles(Destination), Has.Length.EqualTo(again.FileCount).And.Length.EqualTo(requested == "clip.parts" ? 3 : 1));
    }

    [AvaloniaTest]
    [TestCase("frame.parts", "_0", "frame_0.parts")]
    [TestCase("frame.parts", "-0001", "frame-0001.parts")]
    [TestCase("frame.parts", ".02", "frame.02.parts")]
    [TestCase("frame.parts", " 3", "frame 3.parts")]
    [TestCase("2026.parts", "0004", "20260004.parts")]
    public async Task A_sequence_of_one_keeps_its_number(string requested, string suffix, string numbered)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 1, PartName = (stem, _) => $"{stem}{suffix}.parts" };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        Directory.CreateDirectory(Destination);
        string original = Path.Combine(Destination, requested);
        File.WriteAllText(original, "earlier");

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, requested));
        (string file, long bytes) = await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That(File.ReadAllText(original), Is.EqualTo("earlier"));
        Assert.That((file, bytes), Is.EqualTo((Path.Combine(Destination, numbered), 10)));
        Assert.That(File.ReadAllText(file), Is.EqualTo(numbered[^10..]));
    }

    // The other computer names the files of a sequence after the name that it has cleaned up for its own system. Whatever that takes
    // out of the name that was asked for, they arrive under the names that an export on this computer gives, and neither the file of
    // that name nor one of the sequence that the cleaned name stands for is changed.
    [AvaloniaTest]
    public async Task A_numbered_result_gets_the_name_that_an_export_here_gives()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        bool asOnWindows = false;
        var there = new FrameEncoder
        {
            PartName = (stem, i) =>
            {
                // The other computer is this one, so its name is cleaned up again where it has to stand for a Windows computer.
                if (asOnWindows) stem = Path.GetFileNameWithoutExtension(CleanUpAsOnWindows(stem + ".parts"));
                return $"{stem}_{i:0000}.parts";
            },
        };
        LinkedComputer studio = await app.AddAsync("Studio PC", there);
        SentExportRequest request = await CreateRequestAsync(studio, there, "frame.parts");
        var scene = new Scene(64, 36, "here") { Duration = { Value = MediaTime.FromSeconds(0.1) } };
        // Each name, with the start of the names of the sequence that a computer which cleans it up may write.
        (string Name, string Neighbour)[] names =
        [
            ("frame.parts", "frame"),
            (" frame.parts", "frame"),
            ("frame .parts", "frame"),
            ("frame..parts", "frame"),
            ("fr\u0001ame.parts", "frame"),
            ("\u0001.parts", ""),
            ("?.parts", ""),
            ("what?.parts", "what"),
            ("? frame.parts", "frame"),
            ("a<b>c:d\"e|f*g\\h.parts", "abcdefgh"),
        ];
        // Windows cannot have the files of some of these names, which are left out there.
        var combinations =
            from isWindows in (bool[])[false, true]
            from count in (int[])[1, 3]
            from entry in names
            where !OperatingSystem.IsWindows() || entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            select (isWindows, count, entry.Name, entry.Neighbour);
        using (Assert.EnterMultipleScope())
        {
            foreach ((int index, (bool isWindows, int count, string name, string neighbour)) in combinations.Index())
            {
                string combination =
                    $"'{name.Replace("\u0001", "\\u0001")}', {count} file(s), named {(isWindows ? "as on Windows" : "as on this computer")}";
                var job = new ExportJob(scene, TestShell.FontManager, TestShell.Decoders) { FrameRate = new Rational(30, 1), SampleRate = 44100 };
                string here = Directory.CreateDirectory(Path.Combine(_folder, "here", $"{index}")).FullName;
                ExportJobResult local = await job.RunAsync(new FrameEncoder { PartCount = count }, Path.Combine(here, name), CancellationToken.None);
                string[] expected = [.. local.PublishedFiles.Select(path => Path.GetFileName(path))];

                string folder = Directory.CreateDirectory(Path.Combine(Destination, $"{index}")).FullName;
                int neighbours = neighbour == Path.GetFileNameWithoutExtension(name) ? 0 : count;
                string[] kept = [name, .. Enumerable.Range(0, neighbours).Select(i => $"{neighbour}_{i:0000}.parts")];
                foreach (string file in kept) File.WriteAllText(Path.Combine(folder, file), "earlier");

                (asOnWindows, there.PartCount) = (isWindows, count);
                SentExport export = app.Exports.Start(request with
                {
                    Output = Guid.NewGuid(),
                    Destination = Path.Combine(folder, name),
                    Settings = request.Settings with { FileName = name },
                });
                (string First, long Bytes) result = default;
                Exception? failure = null;
                try
                {
                    result = await export.Completion.WaitAsync(TestLimits.Hang);
                }
                catch (SentExportException ex)
                {
                    failure = ex;
                }

                Assert.That(failure, Is.Null, combination);
                Assert.That(result, Is.EqualTo((Path.Combine(folder, expected[0]), 10L * count)), combination);
                Assert.That(
                    Directory.GetFiles(folder).Select(path => $"{Path.GetFileName(path)}: {File.ReadAllText(path)}"),
                    Is.EquivalentTo((string[])[.. kept.Select(file => $"{file}: earlier"), .. expected.Select((file, i) => $"{file}: {i:0000}.parts")]),
                    combination);
            }
        }
    }

    // What a Windows computer makes of a name before it hands it to its encoder.
    private static string CleanUpAsOnWindows(string name)
        => string.Concat(name.Where(c => !char.IsControl(c) && !"<>:\"/\\|?*".Contains(c))).Trim().TrimEnd('.');

    [AvaloniaTest]
    [TestCase("frame2.parts")]
    [TestCase("other_0.parts")]
    [TestCase("frame2_0.other")]
    public async Task Any_other_single_file_goes_to_the_requested_path(string name)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 1, PartName = (_, _) => name };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "frame2.parts"));
        (string file, long bytes) = await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That((file, bytes), Is.EqualTo((Path.Combine(Destination, "frame2.parts"), 10)));
        Assert.That(File.ReadAllText(file), Is.EqualTo(name[^10..]));
    }

    // As when this one is away from home: neither has an address for the other one, and they find each other with WebRTC.
    [AvaloniaTest]
    public async Task A_computer_in_another_network_makes_the_export()
    {
        static RemoteContentRoute CreateRoute() => new()
        {
            OnlyAddress = IPAddress.Loopback,
            CanDial = false,
            ListenTimeout = TimeSpan.FromMilliseconds(50),
            PeerTimeout = TestLimits.Hang,
        };
        var peers = new WebRtcPeers { Servers = [] };
        await using AppWithComputers app = await AppWithComputers.StartAsync(CreateRoute(), peers: peers);
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder, route: CreateRoute(), peers: peers);

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples", seconds: 5));
        (string file, long bytes) = await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That(bytes, Is.Positive.And.EqualTo(new FileInfo(file).Length));
        Assert.That(studio.Contents.Contains(await ContentHashes.ComputeAsync(Media, CancellationToken.None)), Is.True);
    }

    [AvaloniaTest]
    public async Task It_says_how_loud_the_sound_came_out()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");

        SentExport export = app.Exports.Start(request with { Settings = request.Settings with { Loudness = new LoudnessTarget(-20) } });
        await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That(export.Loudness, Is.EqualTo(-20).Within(0.3));
        Assert.That(OutputResult.FromJson(export.Info.Result)?.Loudness, Is.EqualTo(export.Loudness));
    }

    [AvaloniaTest]
    public async Task It_says_when_its_file_could_not_take_the_chapters()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");

        SentExport export = app.Exports.Start(request with { Chapters = new SentExportChapters([new ExportChapter(0, "Intro")], "Scene") });
        await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That((export.LacksChapters, export.Chapters), Is.EqualTo((true, (string?)null)));
    }

    // As with an export on this computer, nothing is left half new.
    [AvaloniaTest]
    public async Task A_sequence_that_cannot_be_put_in_place_changes_nothing()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 3 };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Combine(Destination, "clip_0000.parts"), "earlier");
        // No file can take the place of a folder.
        Directory.CreateDirectory(Path.Combine(Destination, "clip_0002.parts"));

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "clip.parts"));

        await Assert.ThatAsync(() => export.Completion.WaitAsync(TestLimits.Hang), Throws.Exception.Not.InstanceOf<TimeoutException>());
        Assert.That(File.ReadAllText(Path.Combine(Destination, "clip_0000.parts")), Is.EqualTo("earlier"));
        Assert.That(Directory.GetFileSystemEntries(Destination).Select(Path.GetFileName), Is.EquivalentTo(new[] { "clip_0000.parts", "clip_0002.parts" }));
    }

    // Whatever the other computer says, it changes no other file here.
    [AvaloniaTest]
    [TestCase("photo_0000.parts")]
    [TestCase("clip.project")]
    [TestCase("clip final.parts")]
    public async Task Files_that_are_not_of_the_export_are_refused(string name)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { PartCount = 2, PartName = (stem, i) => i == 0 ? $"{stem}_0000.parts" : name };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Combine(Destination, name), "mine");

        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "clip.parts"));

        SentExportException? error = await Assert.ThrowsAsync<SentExportException>(() => export.Completion.WaitAsync(TestLimits.Hang));
        Assert.That((error!.Message, error.InnerException), Is.EqualTo((string.Format(ExportStrings.Computer_Failed, "Studio PC"), error.InnerException as InvalidDataException)));
        Assert.That(Directory.GetFiles(Destination).Select(Path.GetFileName), Is.EqualTo(new[] { name }));
        Assert.That(File.ReadAllText(Path.Combine(Destination, name)), Is.EqualTo("mine"));
    }

    [AvaloniaTest]
    public async Task A_file_that_is_saved_while_it_is_sent_is_sent_as_it_is_then()
    {
        var gate = new GatedStream();
        await using AppWithComputers app = await AppWithComputers.StartAsync(LinkedComputers.CreateRoute(gate.Around));
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        // Longer than what is read ahead.
        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples", seconds: 60));
        await gate.Reached.WaitAsync(TestLimits.Hang);

        // As long as before, and of the same time, as some programs keep it.
        byte[] sound = File.ReadAllBytes(Media);
        DateTime time = File.GetLastWriteTimeUtc(Media);
        Array.Clear(sound, sound.Length / 2, sound.Length / 2);
        File.WriteAllBytes(Media, sound);
        File.SetLastWriteTimeUtc(Media, time);
        gate.Open();
        await export.Completion.WaitAsync(TestLimits.Hang);

        Assert.That(studio.Contents.Contains(await ContentHashes.ComputeAsync(Media, CancellationToken.None)), Is.True);
        Assert.That(File.Exists(Path.Combine(Destination, "song.samples")), Is.True);
    }

    // As a laptop that is taken along. The two still hear each other then, and only the files do not get through.
    [AvaloniaTest]
    public async Task Sending_goes_on_once_the_two_are_in_one_network_again()
    {
        var gate = new GatedStream(free: 1_000_000);
        await using AppWithComputers app = await AppWithComputers.StartAsync(gate.CreateRoute());
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples", seconds: 60));
        await gate.Reached.WaitAsync(TestLimits.Hang);

        gate.Cut();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => export.Progress.Value.Elsewhere is { IsCutOff: true } || export.Completion.IsCompleted, TestLimits.Hang);
        gate.Open();

        await export.Completion.WaitAsync(TestLimits.Hang);
        Assert.That(File.Exists(Path.Combine(Destination, "song.samples")), Is.True);
    }

    [AvaloniaTest]
    public async Task What_the_next_start_is_to_receive_waits_for_the_network_too()
    {
        var gate = new GatedStream(free: int.MaxValue);
        await using AppWithComputers app = await AppWithComputers.StartAsync(gate.CreateRoute());
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        await app.Exports.Start(request).Sent.WaitAsync(TestLimits.Hang);
        await app.StopServiceAsync();
        gate.Cut();

        await app.StartServiceAsync();
        SentExport export = app.Exports.Find(request.Output)!;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => export.Progress.Value.Elsewhere is { Step: OutputStep.Receiving, IsCutOff: true } || export.Completion.IsCompleted, TestLimits.Hang);
        gate.Open();

        await export.Completion.WaitAsync(TestLimits.Hang);
        Assert.That(File.Exists(Path.Combine(Destination, "song.samples")), Is.True);
    }

    // As on a drive that is full. The next start would not know of it, so Beutl asks before it closes.
    [AvaloniaTest]
    public async Task One_that_cannot_be_kept_for_the_next_start_needs_this_Beutl()
    {
        var gate = new GatedStream();
        await using AppWithComputers app = await AppWithComputers.StartAsync(LinkedComputers.CreateRoute(gate.Around));
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples"));
        await gate.Reached.WaitAsync(TestLimits.Hang);
        // No file can take the place of a folder.
        Directory.CreateDirectory(Path.Combine(app.SentDirectory, export.Info.Id.ToString("N"), SentExports.RecordFile));
        gate.Open();

        await HeadlessTestHelpers.WaitUntilAsync(() => export.Progress.Value.Elsewhere is { Step: OutputStep.Exporting }, TestLimits.Hang);
        Assert.That(export.GoesOnElsewhere, Is.False);
        release.SetResult();
        await export.Completion.WaitAsync(TestLimits.Hang);
        Assert.That(File.Exists(Path.Combine(Destination, "song.samples")), Is.True);
    }

    // The other computer could do nothing with a part of it, so nothing is left to go on with.
    [AvaloniaTest]
    public async Task One_that_was_not_sent_when_Beutl_closed_is_gone()
    {
        var gate = new GatedStream();
        await using AppWithComputers app = await AppWithComputers.StartAsync(LinkedComputers.CreateRoute(gate.Around));
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        SentExport export = app.Exports.Start(request);
        await gate.Reached.WaitAsync(TestLimits.Hang);
        Assert.That(export.GoesOnElsewhere, Is.False, "Beutl asks before it closes");

        await app.StopServiceAsync();
        Assert.That(export.Completion.IsCanceled, Is.True);
        gate.Open();
        await app.StartServiceAsync();

        Assert.That((app.Exports.HasExportOf(request.SceneId), app.Exports.Find(request.Output)), Is.EqualTo((false, (SentExport?)null)));
        Assert.That(Directory.EnumerateFileSystemEntries(app.SentDirectory), Is.Empty);
        Assert.That(encoder.Started, Is.Zero);
    }

    // Its Beutl was closed as well, which stops what it was making, or it has kept it for longer than a day.
    [AvaloniaTest]
    public async Task The_next_start_hears_that_the_other_computer_has_not_made_it([Values] bool isGone)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        SentExport export = app.Exports.Start(request);
        await export.Sent.WaitAsync(TestLimits.Hang);
        Assert.That(export.GoesOnElsewhere, Is.True, "Beutl closes without a question");

        await app.StopServiceAsync();
        await studio.StopAsync();
        if (isGone) Directory.Delete(studio.ExportsDirectory, recursive: true);
        await studio.StartAsync();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await app.StartServiceAsync();

        string text = string.Format(isGone ? ExportStrings.Computer_Gone : ExportStrings.Computer_Stopped, "Studio PC");
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, TestLimits.Hang);
        Assert.That(notifications.All.Select(notification => notification.Message), Is.EqualTo(new[] { text }));
        Assert.That(app.Exports.HasExportOf(request.SceneId), Is.True);
        OutputResult result = app.Exports.TakeResult(request.Output)!;
        Assert.That((result.End, result.Error, result.Computer), Is.EqualTo((OutputEnd.Failed, text, "Studio PC")));
        Assert.That((app.Exports.TakeResult(request.Output), app.Exports.HasExportOf(request.SceneId)), Is.EqualTo(((OutputResult?)null, false)));
    }

    // The account is restored a while after the start, and the network can take longer.
    [AvaloniaTest]
    public async Task It_goes_on_once_the_user_is_signed_in_again()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        await app.Exports.Start(request).Sent.WaitAsync(TestLimits.Hang);

        await app.StopServiceAsync();
        AccountTestSupport.SetAuthenticatedUser(app.Api, null);
        await app.StartServiceAsync(waitsUntilOnline: false);
        SentExport export = app.Exports.Find(request.Output)!;
        await HeadlessTestHelpers.WaitUntilAsync(() => export.Progress.Value.Elsewhere is { IsCutOff: true }, TestLimits.Hang);
        release.SetResult();
        AccountTestSupport.SetAuthenticatedUser(app.Api);

        (string file, _) = await export.Completion.WaitAsync(TestLimits.Hang);
        Assert.That(file, Is.EqualTo(Path.Combine(Destination, "song.samples")));
        Assert.That(app.Exports.TakeResult(request.Output)?.End, Is.EqualTo(OutputEnd.Finished));
    }

    // Nobody saw it being made then.
    [AvaloniaTest]
    public async Task It_says_whether_it_was_made_while_Beutl_was_closed([Values] bool wasMade)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        await app.Exports.Start(request).Sent.WaitAsync(TestLimits.Hang);

        await app.StopServiceAsync();
        if (wasMade)
        {
            release.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => encoder.Started == 1 && studio.Outputs.Count == 0, TestLimits.Hang);
        }

        await app.StartServiceAsync();
        SentExport export = app.Exports.Find(request.Output)!;
        if (!wasMade)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => export.Progress.Value.Elsewhere is { Step: OutputStep.Exporting }, TestLimits.Hang);
            release.SetResult();
        }

        await export.Completion.WaitAsync(TestLimits.Hang);
        Assert.That((export.Progress.Value.Elsewhere?.Step, export.Progress.Value.Elsewhere?.WasMadeMeanwhile), Is.EqualTo((OutputStep.Receiving, wasMade)));
    }

    // The other computer tells nothing of an export that waits for its turn there.
    [AvaloniaTest]
    public async Task A_connection_that_comes_back_is_told_before_there_is_any_news()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var release = new TaskCompletionSource();
        var encoder = new FrameEncoder { Release = release.Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExport first = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples"));
        await first.Sent.WaitAsync(TestLimits.Hang);
        SentExport second = app.Exports.Start(await CreateRequestAsync(studio, encoder, "next.samples"));
        // Nothing else is on its way after that.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => studio.Answered.Count(method => method == RemoteComputerExportMethods.Status) >= 2, TestLimits.Hang);

        app.Others.Relay.Refuse = true;
        await app.Others.Relay.DropAllAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => second.Progress.Value.Elsewhere is { IsCutOff: true }, TestLimits.Hang);
        app.Others.Relay.Refuse = false;
        await HeadlessTestHelpers.WaitUntilAsync(() => second.Progress.Value.Elsewhere is { Step: OutputStep.Waiting, IsCutOff: false }, TestLimits.Hang);

        release.SetResult();
        await Task.WhenAll(first.Completion, second.Completion).WaitAsync(TestLimits.Hang);
    }

    // Nobody would tell the other computer otherwise, which goes on for as long as the export takes.
    [AvaloniaTest]
    public async Task One_that_is_stopped_while_the_other_computer_is_away_stops_there_later([Values] bool restarts)
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        SentExport export = app.Exports.Start(request);
        await export.Sent.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => studio.Outputs.Count == 1, TestLimits.Hang);
        app.Others.Relay.Refuse = true;
        await app.Others.Relay.DropAllAsync();

        export.Stop();
        await Assert.ThatAsync(() => export.Completion.WaitAsync(TestLimits.Hang), Throws.InstanceOf<OperationCanceledException>());
        Assert.That((app.Exports.Find(request.Output), app.Exports.HasExportOf(request.SceneId)), Is.EqualTo(((SentExport?)null, false)));
        if (restarts)
        {
            await app.StopServiceAsync();
            await app.StartServiceAsync(waitsUntilOnline: false);
            Assert.That(app.Exports.HasExportOf(request.SceneId), Is.False);
        }

        Assert.That(studio.Outputs, Has.Count.EqualTo(1));
        app.Others.Relay.Refuse = false;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => studio.Outputs.Count == 0 && !Directory.EnumerateFileSystemEntries(app.SentDirectory).Any(), TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task What_nobody_has_asked_for_in_a_month_is_forgotten()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        LinkedComputer studio = await app.AddAsync("Studio PC", new FrameEncoder());
        await app.StopServiceAsync();
        Guid scene = Guid.NewGuid(), kept = Guid.NewGuid(), old = Guid.NewGuid();
        WriteRecord(kept, days: 29);
        WriteRecord(old, days: 31);

        await app.StartServiceAsync();

        Assert.That((app.Exports.TakeResult(kept)?.File, app.Exports.TakeResult(old)), Is.EqualTo(("song.mp3", (OutputResult?)null)));
        Assert.That(Directory.EnumerateFileSystemEntries(app.SentDirectory), Is.Empty);

        void WriteRecord(Guid output, int days)
        {
            var result = new OutputResult(OutputEnd.Finished, DateTimeOffset.Now.AddDays(-days), TimeSpan.Zero, "song.mp3", 1000);
            var record = new SentExport.Record(
                Guid.NewGuid(), output, scene, studio.Key.Value, studio.Name, "song.mp3", DateTimeOffset.Now, Result: result.ToJson());
            string folder = Directory.CreateDirectory(Path.Combine(app.SentDirectory, record.Id.ToString("N"))).FullName;
            File.WriteAllBytes(Path.Combine(folder, "export.json"), JsonSerializer.SerializeToUtf8Bytes(record, RemoteJson.Options));
        }
    }

    [AvaloniaTest]
    public async Task What_is_to_be_sent_and_how_fast_is_known_before()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder();
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExportRequest request = await CreateRequestAsync(studio, encoder, "song.samples");
        var scene = (SceneToSend)request.Source;
        ComputerExportPackage package = await Task.Run(() => ComputerExportPackage.Create(
            scene.Scene, null, request.Settings.Format, scene.Fonts, scene.MinAppVersion));

        // A small file says nothing of the speed.
        app.Exports.LearnSpeed(studio.Key, 1000, TimeSpan.FromSeconds(1));
        SentExportForecast before = await ForecastAsync();
        Assert.That((before.ToSend, before.HasFiles, before.Problems.Count), Is.EqualTo((new FileInfo(Media).Length, true, 0)));
        Assert.That(before.Speed, Is.Null.Or.GreaterThan(1000), "not every system knows how fast the loopback is");
        app.Exports.LearnSpeed(studio.Key, 20_000_000, TimeSpan.FromSeconds(2));
        Assert.That((await ForecastAsync()).Speed, Is.EqualTo(10_000_000));

        await app.Exports.Start(request).Completion.WaitAsync(TestLimits.Hang);
        Assert.That((await ForecastAsync()).ToSend, Is.Zero);

        Task<SentExportForecast> ForecastAsync()
            => app.Exports.ForecastAsync(studio.Key, package, request.Settings.Format, CancellationToken.None).WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task The_end_of_the_link_ends_it()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var encoder = new FrameEncoder { Release = new TaskCompletionSource().Task };
        LinkedComputer studio = await app.AddAsync("Studio PC", encoder);
        SentExport export = app.Exports.Start(await CreateRequestAsync(studio, encoder, "song.samples"));
        await export.Sent.WaitAsync(TestLimits.Hang);

        await studio.Host.UnlinkAsync(app.Service.Host.PublicKey!);

        SentExportException? error = await Assert.ThrowsAsync<SentExportException>(() => export.Completion.WaitAsync(TestLimits.Hang));
        Assert.That(error!.Message, Is.EqualTo(string.Format(ExportStrings.Computer_Unlinked, "Studio PC")));
        // The other computer still tells this one, which saves it.
        await HeadlessTestHelpers.WaitUntilAsync(() => !app.Service.Store.IsLinked(studio.Key), TestLimits.Hang);
    }

    private string Media => Path.Combine(_folder, "sound.wav");

    private string Destination => Path.Combine(_folder, "exports");

    // For a second of a tone, as the export panel does it. seconds is how long the file with it is.
    private async Task<SentExportRequest> CreateRequestAsync(LinkedComputer computer, ControllableEncodingExtension encoder, string file, int seconds = 1)
    {
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("sent-export", duration: MediaTime.FromSeconds(1));
        ComputerExportHostTests.WriteSound(Media, seconds);
        await TestShell.AddElementAsync(
            editor, () => new SourceSound { Source = { Value = ComputerExportHostTests.OpenSound(Media) } }, MediaTime.Zero, MediaTime.FromSeconds(1));
        EncodingController controller = encoder.CreateController(file);
        controller.VideoSettings.FrameRate.Value = scene.GetFrameRate();
        controller.AudioSettings.SampleRate.Value = scene.GetSampleRate();
        return new SentExportRequest(
            Guid.NewGuid(), new ExportComputer(computer.Key, computer.Name), Path.Combine(Destination, file), scene.Id.Value,
            new SceneToSend(SceneSnapshot.Capture(scene), null, TestShell.FontManager, FileFormat.Floor),
            new ComputerExportSettings(file, ComputerExportFormats.Describe(encoder, controller), null, null, FrameFitMode.Letterbox, 1, null));
    }

    // Holds back what is written after the first bytes, which are those of a file.
    private sealed class GatedStream(int free = 40_000)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _isCut;

        public int Free => free;

        public Task Reached => _reached.Task;

        // From then on there is no way through, until it opens.
        public void Cut()
        {
            _isCut = true;
            _open.TrySetException(new IOException("The network is gone."));
        }

        public void Open()
        {
            _isCut = false;
            _open.TrySetResult();
        }

        // short wait: nobody gets through to this computer once it is cut off, and until then it can connect to them itself
        public RemoteContentRoute CreateRoute() => new()
        {
            OnlyAddress = IPAddress.Loopback,
            DialTimeout = TestLimits.Hang,
            ListenTimeout = TimeSpan.FromMilliseconds(100),
            Wrap = Around,
        };

        public Stream Around(Stream stream)
            => _isCut ? throw new IOException("There is no network.") : _open.Task.IsCompleted ? stream : new Gated(stream, this);

        private sealed class Gated(Stream stream, GatedStream gate) : Stream
        {
            private long _written;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _written += buffer.Length;
                if (_written > gate.Free)
                {
                    gate._reached.TrySetResult();
                    await gate._open.Task.WaitAsync(cancellationToken);
                }

                await stream.WriteAsync(buffer, cancellationToken);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => stream.ReadAsync(buffer, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => stream.FlushAsync(cancellationToken);

            public override void Flush() => stream.Flush();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) stream.Dispose();
                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync() => stream.DisposeAsync();
        }
    }
}
