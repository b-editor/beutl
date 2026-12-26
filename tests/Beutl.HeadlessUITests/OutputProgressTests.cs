using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// An export runs from a snapshot of the scene and leaves the window free, so it tells how far it is and what came of it.
[TestFixture]
[NonParallelizable]
public sealed class OutputProgressTests
{
    // A scene that starts between two frames is exported from the nearest frame (#6258).
    // At 30 fps the scene runs from 0.7 frames after frame 0 to 0.4 frames after frame 10, so it holds frames 1 to 9. At
    // 59 fps, where a frame is not a whole number of flicks, it runs from frame 14.7 to 29.5 and holds frames 15 to 29.
    [AvaloniaTest]
    [TestCase(30, 16_464_000, 244_608_000, 1, 9)]
    [TestCase(59, 175_802_034, 352_800_000, 15, 15)]
    public async Task The_export_counts_the_frames_from_a_start_between_frames(
        int sceneRate, long startFlicks, long endFlicks, int firstFrame, int frames)
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-start");
        var rate = new Rational(sceneRate);
        var start = new MediaTime(startFlicks);
        editor.Scene.FrameRate.Value = rate;
        editor.Scene.Start.Value = start;
        editor.Scene.Duration.Value = new MediaTime(endFlicks) - start;
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-start"), "out.mp4");
        long frameCount = 0;
        long sampleCount = 0;
        long sampleRate = 0;
        output.SelectedEncoder.Value = new OneFileEncoder((frameProvider, sampleProvider) =>
        {
            frameCount = frameProvider.FrameCount;
            sampleCount = sampleProvider.SampleCount;
            sampleRate = sampleProvider.SampleRate;
        });

        await output.RunAsync(CancellationToken.None);

        // The seconds of picture and of sound, from the first frame to the end of the scene.
        double seconds = (new MediaTime(endFlicks) - MediaTime.FromFrames(firstFrame, rate)).ToSeconds();
        Assert.Multiple(() =>
        {
            Assert.That(frameCount, Is.EqualTo(frames));
            Assert.That(sampleCount / (double)sampleRate, Is.EqualTo(seconds).Within(1d / sampleRate));
        });
    }

    [AvaloniaTest]
    public async Task A_new_run_starts_from_an_empty_bar()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-new-run");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-new-run"), "out.mp4");
        IOutputProgressSource source = output;
        var atStart = new List<OutputProgress>();
        output.SelectedEncoder.Value = new OneFileEncoder((_, _) => atStart.Add(source.Progress.Value));

        await output.RunAsync(CancellationToken.None);
        await output.RunAsync(CancellationToken.None);

        Assert.That(atStart, Is.EqualTo(new[] { new OutputProgress(OutputStage.Running), new OutputProgress(OutputStage.Running) }));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_run_that_stopped_says_so(bool cancelled)
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-stopped");
        var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-stopped"), "out.mp4");
        OutputProfileItem? entry = null;
        output.SelectedEncoder.Value = new OneFileEncoder((_, _) =>
        {
            if (cancelled)
            {
                entry!.Cancel();
                throw new OperationCanceledException();
            }

            throw new InvalidOperationException("The encoder failed.");
        });
        using OutputProfileItem item = new(output, editor, TestShell.Editor.ActiveWorkspace.Value);
        entry = item;

        Assert.That(item.TryStart(out Task? run), Is.True);
        await Task.WhenAny(run!).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(run!.IsCanceled, Is.EqualTo(cancelled));
            Assert.That(item.Result?.End, Is.EqualTo(cancelled ? OutputEnd.Stopped : OutputEnd.Failed));
            Assert.That(item.Result?.Error, Is.EqualTo(cancelled ? null : "The encoder failed."));
            Assert.That(item.Result?.File, Is.Null);
        });
    }

    // An encoder goes on writing after its last sample, so the last sample's sizes are not the file's.
    [AvaloniaTest]
    public async Task A_finished_run_shows_the_size_of_its_file()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-finished");
        var output = new OutputViewModel(editor);
        string destination = Path.Combine(TestShell.NewWorkspace("output-finished"), "out.mp4");
        output.DestinationFile.Value = destination;
        output.SelectedEncoder.Value = new OneFileEncoder();
        using var item = new OutputProfileItem(output, editor, TestShell.Editor.ActiveWorkspace.Value);

        Assert.That(item.TryStart(out Task? run), Is.True);
        await run!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(item.Result?.End, Is.EqualTo(OutputEnd.Finished));
            Assert.That(item.Result?.File, Is.EqualTo(destination));
            Assert.That(item.Result?.Bytes, Is.EqualTo(OneFileController.FileLength));
        });
    }

    // A run stopped before it starts wrote nothing, so the file of the one before must not read as its own.
    [AvaloniaTest]
    public async Task A_run_stopped_by_a_missing_file_reports_nothing_of_the_last_one()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-missing");
        string workspace = TestShell.NewWorkspace("output-missing");
        var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(workspace, "out.mp4");
        output.SelectedEncoder.Value = new OneFileEncoder();
        using var item = new OutputProfileItem(output, editor, TestShell.Editor.ActiveWorkspace.Value);
        Assert.That(item.TryStart(out Task? first), Is.True);
        await first!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(item.Result?.File, Is.Not.Null);

        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var source = new VideoSource();
                source.ReadFrom(new Uri(Path.Combine(workspace, "missing.mov")));
                var video = new Graphics.SourceVideo();
                video.Source.Value = source;
                return video;
            },
            MediaTime.Zero,
            MediaTime.FromSeconds(1));
        Assert.That(item.TryStart(out Task? second), Is.True);
        await Task.WhenAny(second!).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(second!.IsFaulted, Is.True);
            Assert.That(item.Result?.End, Is.EqualTo(OutputEnd.Failed));
            Assert.That(item.Result?.File, Is.Null);
            Assert.That(item.Result?.Bytes, Is.Zero);
        });
    }

    // Closing the scene leaves the run going, and then the title bar and the queue's row for it are what show it.
    [AvaloniaTest]
    public async Task The_status_shows_how_far_a_run_is_and_its_row_can_stop_it([Values] bool closed)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("output-status", duration: MediaTime.FromSeconds(1));
        var encoder = new HeldEncoder();
        using OutputProfileItem profile = CreateHeldProfile(editor, encoder);

        Assert.That(profile.TryStart(out Task? run), Is.True);
        await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (closed)
            profile.Dispose();
        HeadlessTestHelpers.Settle();
        using var row = new RunningOutputViewModel(TestShell.Editor.RunningOutputs.Value.Single());
        Assert.Multiple(() =>
        {
            Assert.That(row.Title, Is.EqualTo($"{Path.GetFileName(scene.Uri!.LocalPath)} - Held"));
            Assert.That(row.Status.Value, Is.EqualTo($"{0.5:P0}"));
            Assert.That(TestShell.MainViewModel.Status.OutputProgress.Value, Is.EqualTo(0.5).Within(0.001));
        });

        row.Stop();
        await Task.WhenAny(run!).WaitAsync(TimeSpan.FromSeconds(10));
        HeadlessTestHelpers.Settle();

        Assert.That(run!.IsCanceled, Is.True);
        Assert.That(TestShell.MainViewModel.Status.RunningOutputCount.Value, Is.Zero);
    }

    // A long image sequence takes a while to publish, so a run can still be stopped then.
    [AvaloniaTest]
    public async Task A_run_is_publishing_once_everything_is_encoded([Values] bool stopped)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("output-publishing", duration: MediaTime.FromSeconds(1));
        var encoder = new HeldEncoder();
        encoder.Release.SetResult();
        using OutputProfileItem profile = CreateHeldProfile(editor, encoder);
        IRunningOutput output = profile;
        var progress = new List<OutputProgress>();
        using IDisposable subscription = output.Progress.Subscribe(current =>
        {
            progress.Add(current);
            if (stopped && current.Stage == OutputStage.Publishing)
                output.StopWithItsQueue();
        });

        Assert.That(profile.TryStart(out Task? run), Is.True);
        await Task.WhenAny(run!).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(progress.Select(current => (current.Stage, $"{current.Ratio:0.00}")), Is.EqualTo(new[]
            {
                (OutputStage.Waiting, ""),
                (OutputStage.Running, ""),
                (OutputStage.Running, "0.50"),
                (OutputStage.Publishing, "1.00")
            }));
            Assert.That(run!.IsCanceled, Is.EqualTo(stopped));
            Assert.That(File.Exists(((OutputViewModel)profile.Context).DestinationFile.Value), Is.EqualTo(!stopped));
        });
    }

    private static OutputProfileItem CreateHeldProfile(EditViewModel editor, HeldEncoder encoder)
    {
        var output = new OutputViewModel(editor);
        output.Name.Value = "Held";
        output.DestinationFile.Value = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "out.held");
        output.SelectedEncoder.Value = encoder;
        return new OutputProfileItem(output, editor, TestShell.Editor.ActiveWorkspace.Value);
    }

    private sealed class OneFileEncoder(Action<IFrameProvider, ISampleProvider>? encoding = null) : ControllableEncodingExtension
    {
        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".mp4";
        }

        public override EncodingController CreateController(string file) => new OneFileController(file, encoding);
    }

    private sealed class OneFileController(string outputFile, Action<IFrameProvider, ISampleProvider>? encoding)
        : EncodingController(outputFile)
    {
        public const int FileLength = 2048;

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override async ValueTask Encode(
            IFrameProvider frameProvider, ISampleProvider sampleProvider, CancellationToken cancellationToken)
        {
            encoding?.Invoke(frameProvider, sampleProvider);
            await File.WriteAllBytesAsync(OutputFile, new byte[FileLength], cancellationToken);
        }
    }
}
