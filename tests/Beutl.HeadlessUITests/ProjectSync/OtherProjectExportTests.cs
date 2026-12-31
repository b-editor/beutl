using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.OutputTab;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Language;
using Beutl.Media;
using Beutl.Models;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.Views;
using Beutl.Views.Export;
using Moq;

namespace Beutl.HeadlessUITests.ProjectSync;

// The export of a project of another computer: that one makes it, and the file comes to this one. The sound of the scene is exported,
// which needs no graphics card.
[TestFixture, NonParallelizable]
public sealed class OtherProjectExportTests
{
    private const string StudioName = "Studio PC";
    private const string File = "trip.mp3";
    private OtherProjectStage _stage = null!;

    private ExportPanelViewModel Panel => _stage.Panel;

    private string Destination => _stage.Harness.PathOf(File);

    // Every test disposes it itself, as nothing is torn down after one that fails.
    private async Task<OtherProjectStage> StartAsync(bool isOld = false, bool opensPanel = true)
    {
        _stage = await OtherProjectStage.StartAsync(isOld);
        if (!opensPanel) return _stage;

        await _stage.OpenAsync();
        await _stage.Harness.OpenPanelAsync();
        return _stage;
    }

    // Exports the sound, and stands still half way over there.
    private async Task<TaskCompletionSource> StartExportAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stage.StudioEncoder.Release = release.Task;
        await _stage.Harness.NameSoundAsync(File);
        Panel.Export();
        await _stage.UntilAsync(() => Panel.ActiveJobs.Any(job => job.Ratio.Value > 0.4), "The export does not begin.");
        return release;
    }

    // It makes the preview with it, too.
    [AvaloniaTest]
    public async Task FFmpeg_is_installed_there_for_the_preview([Values] bool succeeds)
    {
        await using OtherProjectStage stage = await StartAsync(opensPanel: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpeg = new ExportPanelNoticesTests.MissingFFmpeg(release.Task);
        stage.Studio.Components.Register(ffmpeg);
        await stage.OpenAsync();
        OtherProjectViewModel project = OtherProjectStage.Shown!;
        await stage.UntilAsync(() => stage.Operated.Playback.Asked.Contains("offer"), "Nobody asks for the preview.");

        stage.Operated.Playback.Fail("encoding-failed", ComputerExportServices.FFmpegId);
        await stage.UntilAsync(() => project.Notice.Value?.Text == string.Format(ExportStrings.Computer_NoFFmpeg, StudioName), "Nobody says what is missing.");
        Assert.That(project.Notice.Value!.ActionText, Is.EqualTo(ExportStrings.Install));
        project.Notice.Value.Action!();
        await stage.UntilAsync(() => ffmpeg.Installations == 1 && project.Notice.Value?.ActionText == ExportStrings.Installing, "It is not installed.");

        if (succeeds) release.SetResult();
        else release.SetException(new IOException("The server does not answer."));
        await stage.UntilAsync(() => project.Notice.Value?.Text == (succeeds ? SyncStrings.ViewOnly : string.Format(ExportStrings.Computer_FFmpegNotInstalled, StudioName)),
            "The notice does not change.");
    }

    [AvaloniaTest]
    public async Task The_other_computer_exports_and_the_file_arrives_here()
    {
        await using OtherProjectStage stage = await StartAsync(opensPanel: false);
        ExportButton button = _stage.Window.GetVisualDescendants().OfType<ExportButton>().Single();
        Assert.That(button.IsEffectivelyVisible, Is.False, "There is nothing to export on the start screen.");
        await _stage.OpenAsync();
        Assert.That(button.IsEffectivelyVisible, Is.True);
        HeadlessTestHelpers.Click(button.GetVisualDescendants().OfType<Button>().Single(), move: true, ticks: 4);
        await _stage.Harness.SettleAsync();
        await _stage.Harness.NameSoundAsync(File);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((Panel.HasComputers.Value, Panel.ComputerName.Value), Is.EqualTo((true, StudioName)));
            Assert.That(Panel.GetComputers().Select(computer => (computer.Name, computer.Detail, computer.IsSelected)), Is.EqualTo(new[] { (StudioName, (string?)null, true) }));
            Assert.That(Panel.ComputersTip, Does.StartWith(StudioName));
            Assert.That(_stage.Harness.Notices, Is.Empty);
            // Windows tells how fast its own address is, and then the time stands behind it.
            Assert.That(Panel.TimeText.Value, Does.StartWith(string.Format(ExportStrings.ToReceive, Panel.SizeText.Value)));
            Assert.That(Panel.SizeText.Value, Is.Not.Empty);
            Assert.That(Panel.CanExport.Value, Is.True);
        }

        Panel.Export();
        await _stage.Harness.WaitUntilIdleAsync();

        ExportJobViewModel job = Panel.PastJobs.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.IsCompleted.Value, Is.True, job.Status.Value);
            Assert.That(job.Status.Value, Does.EndWith(ExportFormat.Separator + StudioName));
            Assert.That((job.Item.Result?.File, new FileInfo(Destination).Length), Is.EqualTo((Destination, 1000)));
            Assert.That(_stage.StudioEncoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { File }));
            Assert.That(_stage.Harness.Encoder.Encoded, Is.Empty);
            Assert.That(_stage.Studio.Answered, Does.Contain(RemoteComputerExportMethods.StartScene).And.Not.Contain(RemoteContentMethods.Receive), "Nothing is sent.");
        }

        // Neither of the two keeps what is not needed any more.
        await _stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(_stage.Studio.ExportsDirectory).Any(), "The studio keeps the file.");
        await _stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(_stage.App.SentDirectory).Any(), "Something is left here.");
    }

    [AvaloniaTest]
    public async Task The_key_and_the_menu_of_a_scene_here_open_the_panel_too()
    {
        await using OtherProjectStage stage = await StartAsync(opensPanel: false);
        MainMenuItem item = TestShell.MainViewModel.Commands.MenuItems.SelectMany(menu => menu.Items ?? []).Single(item => item.GestureCommand == "editor.export");
        Assert.That(item.Command!.CanExecute(null), Is.False);
        await _stage.OpenAsync();
        Assert.That(item.Command.CanExecute(null), Is.True);
        item.Command.Execute(null);
        HeadlessTestHelpers.Settle();
        Assert.That(Panel.IsOpen.Value, Is.True);

        _stage.Window.GetVisualDescendants().OfType<OtherProjectView>().Single().Focus();
        _stage.Window.KeyPressQwerty(PhysicalKey.E, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        Assert.That(Panel.IsOpen.Value, Is.False);
        await OtherProjectStage.CloseAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(item.Command.CanExecute(null), Is.False);
    }

    // The names, the size and the sound of the video are those of the scene over there, also once they have changed.
    [AvaloniaTest]
    public async Task The_settings_go_by_the_scene_over_there()
    {
        await using OtherProjectStage stage = await StartAsync(opensPanel: false);
        _stage.StudioScene.FrameSize.Value = new PixelSize(1280, 720);
        _stage.StudioScene.ChannelLayout.Value = SpeakerLayout.Mono;
        _stage.TellTimeline();
        await _stage.OpenAsync();
        await _stage.Harness.OpenPanelAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Panel.FileName.Value, Is.EqualTo("Summer trip.mp4"));
            Assert.That(_stage.Harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1280, 720)));
            Assert.That((_stage.Harness.Audio.Channels.Value, _stage.Harness.Audio.SampleRate.Value), Is.EqualTo((1, 44100)));
            Assert.That(Panel.LengthText.Value, Is.EqualTo("0:01"));
            Assert.That(Panel.Purposes.Select(purpose => purpose.Purpose), Does.Not.Contain(ExportPurpose.Extension));
        }

        _stage.StudioScene.FrameSize.Value = new PixelSize(1080, 1920);
        _stage.StudioScene.SampleRate.Value = 48000;
        _stage.StudioScene.ChannelLayout.Value = SpeakerLayout.Stereo;
        _stage.TellTimeline();
        await _stage.UntilAsync(() => _stage.Harness.Video.DestinationSize.Value == new PixelSize(1080, 1920), "The size does not change.");
        Assert.That((_stage.Harness.Audio.Channels.Value, _stage.Harness.Audio.SampleRate.Value), Is.EqualTo((2, 48000)));
    }

    [AvaloniaTest]
    public async Task Only_the_part_that_is_chosen_is_exported()
    {
        await using OtherProjectStage stage = await StartAsync();
        await _stage.Harness.NameSoundAsync(File);
        Panel.RangeStart.Value = 0.2;
        Panel.RangeEnd.Value = 0.7;
        await _stage.Harness.SettleAsync();
        long samples = 0;
        _stage.StudioEncoder.Encoding = (_, sound) =>
        {
            samples = sound.SampleCount;
            return Task.CompletedTask;
        };

        Panel.Export();
        await _stage.Harness.WaitUntilIdleAsync();

        Assert.That(Panel.PastJobs.Single().IsCompleted.Value, Is.True, Panel.PastJobs.Single().Status.Value);
        Assert.That(samples, Is.EqualTo(22050).Within(10));
    }

    [AvaloniaTest]
    public async Task What_is_missing_over_there_is_told_before()
    {
        await using OtherProjectStage stage = await StartAsync();
        await _stage.Harness.NameSoundAsync(File);
        Assert.That(Panel.CanExport.Value, Is.True);

        System.IO.File.Delete(_stage.Sound);
        _stage.StudioScene.Children[0].Length.Value = MediaTime.FromSeconds(0.8);
        _stage.TellTimeline();
        await _stage.UntilAsync(() => _stage.Harness.Notices.Any(), "Nothing is told.");

        Assert.That(_stage.Harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.Computer_NoMedia, StudioName, "sound.wav") }));
        Assert.That(Panel.CanExport.Value, Is.False);

        // Nothing tells that it is back.
        ComputerExportHostTests.WriteSound(_stage.Sound);
        await _stage.UntilAsync(() => Panel.CanExport.Value && !_stage.Harness.Notices.Any(), "It does not go on.");
    }

    [AvaloniaTest]
    public async Task An_older_Beutl_over_there_cannot_do_it()
    {
        await using OtherProjectStage stage = await StartAsync(isOld: true);

        Assert.That(_stage.Harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.Computer_TooOld, StudioName) }));
        Assert.That(Panel.CanExport.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task Nothing_can_be_exported_while_the_other_computer_is_away()
    {
        await using OtherProjectStage stage = await StartAsync();
        await _stage.Studio.StopAsync();
        await _stage.UntilAsync(() => !Panel.CanExport.Value && _stage.Harness.Notices.Any(), "Nothing is told.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stage.Harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.Computer_Offline, StudioName) }));
            Assert.That((Panel.ComputerName.Value, Panel.GetComputers().Single().Detail), Is.EqualTo((StudioName, SettingsStrings.OtherComputers_Offline)));
        }

        await _stage.Studio.StartAsync();
        await _stage.UntilAsync(() => Panel.CanExport.Value && !_stage.Harness.Notices.Any(), "It does not go on.");
    }

    // It does not need the project any more once the studio has taken it on.
    [AvaloniaTest]
    public async Task An_export_goes_on_when_the_project_is_closed([Values] bool restarts)
    {
        await using OtherProjectStage stage = await StartAsync();
        TaskCompletionSource release = await StartExportAsync();
        if (restarts)
        {
            await _stage.RestartAsync(async () =>
            {
                release.SetResult();
                await _stage.UntilAsync(() => _stage.StudioEncoder.Encoded.Count == 1 && _stage.Studio.Outputs.Count == 0, "The studio does not go on.");
            });
        }
        else
        {
            await OtherProjectStage.CloseAsync();
            Assert.That(TestShell.MainViewModel.ExportPanel.Value, Is.Null);
            release.SetResult();
        }

        await _stage.UntilAsync(() => System.IO.File.Exists(Destination) && TestShell.Editor.RunningOutputs.Value.IsEmpty, "The file does not arrive.");
        // The queue has it, and the export button tells of it.
        await _stage.OpenAsync();
        await _stage.UntilAsync(() => Panel.PastJobs.Count == 1, "The queue does not have the export.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Panel.PastJobs.Single().IsCompleted.Value, Is.True, Panel.PastJobs.Single().Status.Value);
            Assert.That(Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Completed));
            Assert.That(_stage.StudioEncoder.Encoded, Has.Count.EqualTo(1));
        }

        // From the menu of its row.
        Panel.PastJobs.Single().Export();
        await _stage.Harness.WaitUntilIdleAsync();
        Assert.That((Panel.PastJobs.Single().IsCompleted.Value, _stage.StudioEncoder.Encoded.Count), Is.EqualTo((true, 2)));
    }

    // Its user goes on with the scene meanwhile.
    [AvaloniaTest]
    public async Task An_export_that_has_begun_there_is_not_asked_for_again()
    {
        await using OtherProjectStage stage = await StartAsync();
        await _stage.Harness.NameSoundAsync(File);
        _stage.Studio.HoldAnswer = method => method == RemoteComputerExportMethods.StartScene ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        Panel.Export();
        await _stage.UntilAsync(() => _stage.StudioEncoder.Encoded.Count == 1 && _stage.Studio.Outputs.Count == 0, "The studio does not export.");

        _stage.StudioScene.Children[0].Length.Value = MediaTime.FromSeconds(0.5);
        _stage.Studio.HoldAnswer = null;
        await _stage.RestartStudioAsync();
        await _stage.Harness.WaitUntilIdleAsync();

        Assert.That(Panel.PastJobs.Single().IsCompleted.Value, Is.True, Panel.PastJobs.Single().Status.Value);
        Assert.That(_stage.StudioEncoder.Encoded, Has.Count.EqualTo(1));
    }

    // As when its user goes to another scene while the two computers do not hear each other.
    [AvaloniaTest]
    public async Task The_exports_stay_with_their_scene([Values] bool isRunning)
    {
        await using OtherProjectStage stage = await StartAsync();
        TaskCompletionSource release = await StartExportAsync();
        if (!isRunning)
        {
            release.SetResult();
            await _stage.Harness.WaitUntilIdleAsync();
        }

        RemoteTimelineOverview scene = _stage.Operated.Timeline;
        await ShowAsync(scene with { Scene = "C:\\Videos\\Summer trip\\Another\\Another.scene" });
        Assert.That((Panel.ActiveJobs.Count, Panel.PastJobs.Count), Is.EqualTo((0, 0)));
        await ShowAsync(scene);
        Assert.That((Panel.ActiveJobs.Count, Panel.PastJobs.Count), Is.EqualTo(isRunning ? (1, 0) : (0, 1)));

        release.TrySetResult();
        await _stage.UntilAsync(() => Panel.PastJobs is [{ IsCompleted.Value: true }], "The export does not end.");

        async Task ShowAsync(RemoteTimelineOverview timeline)
        {
            ExportPanelViewModel before = Panel;
            _stage.Operated.Show(timeline);
            _stage.Operated.End();
            await _stage.UntilAsync(() => OtherProjectStage.Shown!.State.Value == OtherProjectState.Ended, "Nothing tells that it was ended.");
            OtherProjectStage.Shown!.Notice.Value!.Action!();
            await _stage.UntilAsync(() => TestShell.MainViewModel.ExportPanel.Value is { } now && now != before, "The panel is that of the other scene.");
            await _stage.Harness.OpenPanelAsync();
        }
    }

    // The file goes when a newer one comes, and that can be while it is read.
    [AvaloniaTest]
    public async Task A_picture_that_is_gone_does_not_hold_up_the_next_one()
    {
        using var drive = new SyncedFolder();
        await using var editor = new OtherProjectEditor(TestShell.Editor, Mock.Of<IServiceProvider>());
        var scene = new RemoteSceneInfo("Main.scene", "Main", 1920, 1080, "30", 1);
        var project = new RemoteProject("id", "Trip", "Trip.bep", false, 0, 0, RemoteAgentState.Idle, true, null);
        editor.Show(new ExportComputer(RemoteIdentity.Create().PublicKey, StudioName), new RemoteProjectOpened(project, false, [scene], [], scene.Path), scene, drive.Path);
        using var thumbnail = new ExportThumbnail(editor);
        editor.ShowPicture(drive.Get("gone.png"));
        thumbnail.Show(MediaTime.Zero, new PixelSize(160, 90), FrameFitMode.Letterbox);
        editor.ShowPicture(drive.WriteImage("picture.png", SkiaSharp.SKColors.Red));
        thumbnail.Show(MediaTime.Zero, new PixelSize(90, 160), FrameFitMode.Letterbox);

        await HeadlessTestHelpers.WaitUntilAsync(() => thumbnail.Image.Value is not null, TestLimits.Hang, "The newer picture does not show.");
    }

    // The file with the picture can come after the entry: where there was none, where the one that there was has gone, and
    // while the entry still reads that one (#6345).
    [AvaloniaTest]
    public async Task A_remote_entry_gets_its_picture_when_the_file_arrives([Values("missing", "gone", "replaced")] string first)
    {
        await using OtherProjectStage stage = await StartAsync();
        var editor = (OtherProjectEditor)OtherProjectStage.Shown!.Timeline.EditorContext;
        string arrived = stage.StudioDrive.WriteImage("arrived.png", SkiaSharp.SKColors.Red);
        editor.ShowPicture(first == "missing" ? null! : stage.StudioDrive.Get("gone.png"));
        Panel.AddToQueue();
        ExportJobViewModel job = Panel.ActiveJobs.Single();
        Assert.That(job.HasPicture.Value, Is.True);
        // Without a wait, the newer file is there before the entry has heard that the first one cannot be read.
        if (first != "replaced")
        {
            await stage.UntilAsync(() => !job.IsDrawn, "The failed drawing prevented another try.");
            Assert.That(job.Image.Value, Is.Null);
        }

        editor.ShowPicture(arrived);
        await stage.UntilAsync(() => job.Image.Value is not null, "The entry stayed blank.");
    }

    // An entry of the queue keeps the picture that it is handed, so it gets none while another is on its way (#6345).
    [AvaloniaTest]
    public async Task Only_the_picture_that_was_asked_for_last_is_handed_out()
    {
        using var drive = new SyncedFolder();
        await using var editor = new OtherProjectEditor(TestShell.Editor, Mock.Of<IServiceProvider>());
        var scene = new RemoteSceneInfo("Main.scene", "Main", 1920, 1080, "30", 1);
        var project = new RemoteProject("id", "Trip", "Trip.bep", false, 0, 0, RemoteAgentState.Idle, true, null);
        editor.Show(new ExportComputer(RemoteIdentity.Create().PublicKey, StudioName), new RemoteProjectOpened(project, false, [scene], [], scene.Path), scene, drive.Path);
        using var thumbnail = new ExportThumbnail(editor);
        string picture = drive.WriteImage("picture.png", SkiaSharp.SKColors.Red);
        editor.ShowPicture(picture);

        Avalonia.Media.IImage first = await DrawAsync(160, 90);
        Assert.That(thumbnail.Take(), Is.SameAs(first));

        Avalonia.Media.IImage second = await DrawAsync(120, 100);
        Assert.That(thumbnail.Take(), Is.SameAs(second));
        // The one that was handed out is left whole.
        Assert.That(SizeOf(first), Is.EqualTo(new Avalonia.PixelSize(160, 90)));

        // One that cannot be drawn, as where no picture came, leaves the one before showing, which is not handed out then.
        editor.ShowPicture(null!);
        thumbnail.Show(MediaTime.Zero, new PixelSize(160, 90), FrameFitMode.Letterbox);
        Assert.That((thumbnail.Image.Value, thumbnail.Take()), Is.EqualTo((second, (Avalonia.Media.IImage?)null)));

        // One that was not handed out stays the panel's, which disposes of it when another takes its place.
        editor.ShowPicture(picture);
        Avalonia.Media.IImage third = await DrawAsync(200, 100);
        editor.ShowPicture(null!);
        thumbnail.Show(MediaTime.Zero, new PixelSize(100, 200), FrameFitMode.Letterbox);
        Assert.That(thumbnail.Take(), Is.Null);
        editor.ShowPicture(picture);
        await DrawAsync(100, 200);
        Assert.That(() => SizeOf(third), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(SizeOf(second), Is.EqualTo(new Avalonia.PixelSize(120, 100)));

        Task<Avalonia.Media.IImage> DrawAsync(int width, int height)
        {
            thumbnail.Show(MediaTime.Zero, new PixelSize(width, height), FrameFitMode.Letterbox);
            return WaitForAsync(width, height);
        }

        async Task<Avalonia.Media.IImage> WaitForAsync(int width, int height)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => thumbnail.Image.Value is { } image && (image.Size.Width, image.Size.Height) == (width, height), TestLimits.Hang,
                $"There is no picture of {width} × {height}.");
            return thumbnail.Image.Value!;
        }

        static Avalonia.PixelSize SizeOf(Avalonia.Media.IImage image) => ((Avalonia.Media.Imaging.Bitmap)image).PixelSize;
    }

    // The queue shows how far it is, where nothing had to be sent first.
    [AvaloniaTest]
    public async Task The_progress_begins_with_the_export()
    {
        await using OtherProjectStage stage = await StartAsync();
        TaskCompletionSource release = await StartExportAsync();

        // Half of what comes before the file does.
        Assert.That(Panel.ActiveJobs.Single().Ratio.Value, Is.EqualTo(0.45).Within(0.02));
        release.SetResult();
        await _stage.Harness.WaitUntilIdleAsync();
        Assert.That(Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }
}
