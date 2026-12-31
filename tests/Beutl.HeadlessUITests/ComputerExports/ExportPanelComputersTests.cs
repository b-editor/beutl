using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.ViewModels.Tools;
using Beutl.Views;

namespace Beutl.HeadlessUITests.ComputerExports;

// The export panel with other computers of the account, from the choice of one until its file is here. The sound of a scene is
// exported, which needs no graphics card.
[TestFixture, NonParallelizable]
public sealed class ExportPanelComputersTests
{
    private const string StudioName = "Studio PC";
    private const string File = "song.mp3";
    private static readonly RemoteComputerExportProblem s_noKaraoke = new(RemoteComputerExportProblemKind.Types, ["[Karaoke]Karaoke:Caption"]);
    private static readonly string s_noKaraokeText = string.Format(ExportStrings.Computer_NoExtension, "{0}", AppWithComputers.KaraokeName);

    [AvaloniaTest]
    public async Task The_field_is_there_while_the_account_has_another_computer()
    {
        await using var stage = await Stage.StartAsync("computers-field", withStudio: false);
        Assert.That((stage.Panel.HasComputers.Value, stage.Panel.ComputerName.Value), Is.EqualTo((false, ExportStrings.ThisComputer)));

        LinkedComputer studio = await stage.App.AddAsync(StudioName, stage.StudioEncoder);
        await stage.UntilAsync(() => stage.Panel.HasComputers.Value);
        Assert.That(stage.Menu, Is.EqualTo(new[] { (ExportStrings.ThisComputer, null, true), (StudioName, (string?)null, false) }));

        await studio.StopAsync();
        await stage.UntilAsync(() => stage.Menu[^1].Detail == SettingsStrings.OtherComputers_Offline);
        AccountTestSupport.SetAuthenticatedUser(stage.App.Api, null);
        await stage.ReopenAsync();
        Assert.That(stage.Panel.HasComputers.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task A_click_on_the_field_opens_the_menu_of_the_computers()
    {
        await using var stage = await Stage.StartAsync("computers-menu");
        bool overlays = TestAppBuilder.HeadlessOptions.OverlayPopups;
        TestAppBuilder.HeadlessOptions.OverlayPopups = true;
        var window = new Window { Content = new MainView { DataContext = TestShell.MainViewModel }, Width = 1300, Height = 900 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            Button field = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "computers");

            HeadlessTestHelpers.Click(field, move: true, ticks: 4);
            Assert.That(Items().Select(item => (item.Header, item.IsChecked)), Is.EqualTo(new (object?, bool)[]
            {
                (ExportStrings.ThisComputer, true), (StudioName, false), (ExportStrings.ManageComputers, false),
            }));
            HeadlessTestHelpers.Click(Items()[1], move: true, ticks: 4);
            await stage.Harness.SettleAsync();
            Assert.That((stage.Panel.ComputerName.Value, Items().Length), Is.EqualTo((StudioName, 0)));

            HeadlessTestHelpers.Click(field, move: true, ticks: 4);
            Assert.That(Items().Select(item => item.IsChecked), Is.EqualTo(new[] { false, true, false }));
        }
        finally
        {
            ((MainView)window.Content).DataContext = null;
            window.Close();
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlays;
        }

        // Without those of the menu bar, which is in the window on Windows and Linux.
        MenuItem[] Items() => [.. window.GetVisualDescendants().OfType<MenuFlyoutPresenter>()
            .SelectMany(menu => menu.GetVisualDescendants().OfType<MenuItem>()).Where(item => item.IsEffectivelyVisible)];
    }

    [AvaloniaTest]
    public async Task The_file_comes_back_from_the_computer_that_was_chosen()
    {
        await using var stage = await Stage.StartAsync("computers-whole");
        await stage.SelectAsync(StudioName);
        long size = new FileInfo(stage.Media).Length;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stage.Panel.ComputerName.Value, Is.EqualTo(StudioName));
            Assert.That(stage.Harness.Notices, Is.Empty);
            Assert.That(stage.Panel.TimeText.Value, Does.StartWith(string.Format(ExportStrings.ToSend, ExportFormat.Size(size))));
            Assert.That(stage.Panel.CanExport.Value, Is.True);
        }

        stage.Panel.Export();
        await stage.Harness.WaitUntilIdleAsync();

        ExportJobViewModel job = stage.Panel.PastJobs.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.IsCompleted.Value, Is.True, job.Status.Value);
            Assert.That(job.Status.Value, Does.EndWith(ExportFormat.Separator + StudioName));
            Assert.That(job.Item.Result?.File, Is.EqualTo(stage.Harness.PathOf(File)));
            Assert.That(new FileInfo(stage.Harness.PathOf(File)).Length, Is.EqualTo(1000));
            Assert.That(stage.StudioEncoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { File }));
            Assert.That(stage.Harness.Encoder.Encoded, Is.Empty);
            Assert.That(stage.Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Completed));
        }

        // Neither of the two keeps what is not needed any more.
        await stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(stage.Studio.ExportsDirectory).Any());
        await stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(stage.App.SentDirectory).Any());
        await stage.UntilAsync(() => TestShell.Editor.RunningOutputs.Value.IsEmpty);

        // The next export goes there too, and the files are there already.
        await stage.ReopenAsync();
        stage.Panel.ShowExport();
        await stage.Harness.SettleAsync();
        Assert.That((stage.Panel.ComputerName.Value, stage.Panel.TimeText.Value), Is.EqualTo((StudioName, ExportStrings.NothingToSend)));

        await stage.SelectAsync(ExportStrings.ThisComputer);
        await stage.ReopenAsync();
        Assert.That(stage.Panel.ComputerName.Value, Is.EqualTo(ExportStrings.ThisComputer));
    }

    // It would leave the sound as it is mixed, and say nothing.
    [AvaloniaTest]
    public async Task An_earlier_Beutl_cannot_change_the_loudness()
    {
        await using var stage = await Stage.StartAsync("computers-loudness");
        await stage.SelectAsync(StudioName);
        await stage.Harness.ChooseAsync(ExportStrings.Loudness, "-14");
        Assert.That((stage.Harness.Notices.Any(), stage.Panel.CanExport.Value), Is.EqualTo((false, true)));

        // What it answers then is what such a version says.
        stage.Studio.Problems = [];
        await stage.SelectAsync(StudioName);
        Assert.That(stage.Harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.Computer_NoLoudness, StudioName) }));
        Assert.That(stage.Panel.CanExport.Value, Is.False);

        await stage.Harness.ChooseAsync(ExportStrings.Loudness, ExportStrings.Loudness_Unchanged);
        Assert.That((stage.Harness.Notices.Any(), stage.Panel.CanExport.Value), Is.EqualTo((false, true)));
    }

    [AvaloniaTest]
    public async Task A_file_that_cannot_be_opened_here_is_not_told_for_an_export_of_another_computer()
    {
        await using var stage = await Stage.StartAsync("computers-unopenable-local");
        System.IO.File.WriteAllText(stage.Media, "this is not a sound");
        stage.Panel.RangeEnd.Value = 0.5;
        await stage.Harness.SettleAsync();
        string local = string.Format(ExportStrings.UnopenableMedia, "sound.wav");
        await stage.UntilAsync(() => stage.Harness.Notices.Contains(local));
        Assert.That(stage.Panel.CanExport.Value, Is.False);

        await stage.SelectAsync(StudioName);
        await stage.UntilAsync(() => !stage.Harness.Notices.Contains(local));
        Assert.That((stage.Panel.ComputerName.Value, stage.Harness.Notices.Contains(local)), Is.EqualTo((StudioName, false)));
    }

    // The text would look different without it.
    [AvaloniaTest]
    public async Task The_fonts_of_the_project_are_sent_too()
    {
        await using var stage = await Stage.StartAsync("computers-font");
        string folder = Path.Combine(Path.GetDirectoryName(stage.ProjectFile)!, "resources", "fonts");
        ProjectFontChangeTests.WriteFont(folder);
        await stage.ReopenProjectAsync();
        await TestShell.AddElementAsync(stage.Harness.Editor, () => new Beutl.Graphics.Shapes.TextBlock { Text = { Value = "II" }, FontFamily = { Value = ProjectFontChangeTests.Family } },
            MediaTime.Zero, MediaTime.FromSeconds(1), 1);
        await stage.Harness.OpenPanelAsync();
        await stage.SelectAsync(StudioName);

        // The encoder of the test writes a video without drawing anything.
        stage.Panel.Export();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True, stage.Panel.PastJobs.Single().Status.Value);
        Assert.That(stage.Studio.Contents.Contains(await ContentHashes.ComputeAsync(Directory.GetFiles(folder).Single(), CancellationToken.None)), Is.True);
    }

    [AvaloniaTest]
    public async Task Each_computer_exports_one_at_a_time()
    {
        await using var stage = await Stage.StartAsync("computers-lanes");
        var there = new TaskCompletionSource();
        stage.StudioEncoder.Release = there.Task;
        TaskCompletionSource here = stage.Harness.Hold();
        await stage.SelectAsync(StudioName);
        await stage.Harness.AddSoundAsync("a.mp3");
        await stage.Harness.AddSoundAsync("b.mp3");
        stage.Panel.ShowExport();
        await stage.SelectAsync(ExportStrings.ThisComputer);
        await stage.Harness.AddSoundAsync("c.mp3");
        string waiting = StudioName + ExportFormat.Separator + ExportStrings.Waiting;
        Assert.That(stage.Panel.ActiveJobs.Select(job => job.Status.Value), Is.EqualTo(new[] { waiting, waiting, ExportStrings.Waiting }));

        stage.Panel.ExportAll();
        await stage.UntilAsync(() => stage.StudioEncoder.Started == 1 && stage.Harness.Encoder.Started == 1 && stage.Job("a.mp3").Ratio.Value > 0.5);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stage.Panel.ActiveJobs.Where(job => job.IsRunning.Value).Select(job => job.Title.Value), Is.EqualTo(new[] { "a.mp3", "c.mp3" }));
            Assert.That(stage.Job("a.mp3").Status.Value, Does.StartWith(StudioName + ExportFormat.Separator + ExportFormat.Percent(0.5)));
            Assert.That(stage.Job("c.mp3").Status.Value, Does.StartWith(ExportFormat.Percent(0.5)));
            double ratio = (stage.Job("a.mp3").Ratio.Value + stage.Job("c.mp3").Ratio.Value) / 2;
            Assert.That((stage.Panel.ButtonRatio.Value, stage.Panel.ButtonText.Value), Is.EqualTo((ratio, ExportFormat.Percent(ratio))));
            Assert.That(stage.Panel.HasOthers.Value, Is.False, "They are in the queue already.");
        }

        here.SetResult();
        await stage.UntilAsync(() => stage.Panel.PastJobs.Count == 1);
        Assert.That(stage.Panel.QueueText.Value, Is.EqualTo(ExportStrings.KeepEditing));
        there.SetResult();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.StudioEncoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3", "b.mp3" }));
    }

    // ---- the first time

    [AvaloniaTest]
    public async Task The_user_of_a_new_computer_is_asked_once()
    {
        await using var stage = await Stage.StartAsync("computers-first", isLinked: false);

        stage.Select(StudioName);
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 1);
        RemoteLinkRequest request = stage.Studio.Host.LinkRequests.Single();
        await stage.UntilAsync(() => stage.Has(ExportStrings.Computer_Waiting, string.Format(ExportStrings.Computer_Waiting_Detail, StudioName, request.Code)));
        Assert.That((stage.Notice.IsWarning, stage.Notice.Action, stage.Panel.CanExport.Value), Is.EqualTo((false, Strings.Cancel, false)));

        stage.Studio.Host.AllowLink(request);
        await stage.UntilAsync(() => stage.Has(ExportStrings.Computer_Confirm));
        Assert.That(stage.Notice.Detail, Is.EqualTo(string.Format(ExportStrings.Computer_Confirm_Detail, StudioName, request.Code)));
        stage.Notice.Act();

        await stage.UntilAsync(() => stage.Panel.CanExport.Value);
        Assert.That((stage.Harness.Notices, stage.Panel.ComputerName.Value), Is.EqualTo((Array.Empty<string>(), StudioName)));
        stage.Panel.Export();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task A_question_that_is_taken_back_leaves_the_export_to_this_computer()
    {
        await using var stage = await Stage.StartAsync("computers-cancel", isLinked: false);
        stage.Select(StudioName);
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 1 && stage.Has(ExportStrings.Computer_Waiting));

        await stage.Harness.ActOnAsync(Strings.Cancel);
        Assert.That((stage.Panel.ComputerName.Value, stage.Panel.CanExport.Value), Is.EqualTo((ExportStrings.ThisComputer, true)));
        Assert.That(stage.Harness.Notices, Is.Empty);
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 0);

        // The same in the notification or in the settings.
        stage.Select(StudioName);
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 1);
        stage.App.Service.Computers.Cancel(stage.App.Service.Computers.GetComputers().Single());
        await stage.UntilAsync(() => stage.Panel.ComputerName.Value == ExportStrings.ThisComputer && stage.Panel.CanExport.Value);
    }

    [AvaloniaTest]
    public async Task One_that_is_denied_can_be_asked_again()
    {
        await using var stage = await Stage.StartAsync("computers-denied", isLinked: false);
        stage.Select(StudioName);
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 1);

        stage.Studio.Host.DenyLink(stage.Studio.Host.LinkRequests.Single());
        await stage.UntilAsync(() => stage.Has(ExportStrings.Computer_Denied));
        Assert.That((stage.Notice.IsWarning, stage.Panel.CanExport.Value), Is.EqualTo((true, false)));

        stage.Notice.Act();
        await stage.UntilAsync(() => stage.Studio.Host.LinkRequests.Count == 1 && stage.Has(ExportStrings.Computer_Waiting));
    }

    // ---- before an export

    [AvaloniaTest]
    public async Task What_the_other_computer_lacks_is_told_before_the_export()
    {
        await using var stage = await Stage.StartAsync("computers-problems");
        string newer = string.Format(ExportStrings.Computer_Update, StudioName, BeutlApplication.Version);
        await AssertAsync(new(RemoteComputerExportProblemKind.Outdated), ExportStrings.Computer_CannotOpen,
            string.Format(ExportStrings.Computer_Update, StudioName, FileFormat.Floor));
        await AssertAsync(new(RemoteComputerExportProblemKind.Types, ["[Beutl.Engine]Beutl.Graphics.Shapes:RectShape"]), ExportStrings.Computer_CannotOpen, newer);
        await AssertAsync(new(RemoteComputerExportProblemKind.Types, ["[Karaoke]Karaoke:Caption", "[Karaoke]Karaoke:Ruby"]),
            string.Format(ExportStrings.Computer_NoExtension, "{0}", AppWithComputers.KaraokeName), ExportStrings.Computer_NoExtension_Install, ExportStrings.Install);
        // One without a package cannot be sent.
        await AssertAsync(new(RemoteComputerExportProblemKind.Types, ["[Karaoke]Karaoke:Caption", "[Sketch]Sketch:Pen"]),
            string.Format(ExportStrings.Computer_NoExtension, "{0}", AppWithComputers.KaraokeName + ExportStrings.Computer_Names + AppWithComputers.SketchName),
            ExportStrings.Computer_NoExtension_Detail);
        await AssertAsync(new(RemoteComputerExportProblemKind.Component, ["ffmpeg"]), ExportStrings.Computer_NoFFmpeg, null, ExportStrings.Install);
        await AssertAsync(new(RemoteComputerExportProblemKind.Format), ExportStrings.Computer_NoFormat, null);

        stage.Studio.Problems = null;
        await stage.ReopenAsync();
        Assert.That((stage.Harness.Notices, stage.Panel.CanExport.Value), Is.EqualTo((Array.Empty<string>(), true)));

        async Task AssertAsync(RemoteComputerExportProblem problem, string text, string? detail, string? action = null)
        {
            stage.Studio.Problems = [problem];
            await stage.SelectAsync(StudioName);
            Assert.That(stage.Harness.Notices, Is.EqualTo(new[] { string.Format(text, StudioName) }));
            Assert.That((stage.Notice.Detail, stage.Notice.Action, stage.Notice.IsWarning, stage.Panel.CanExport.Value), Is.EqualTo((detail, action, true, false)));
        }
    }

    [AvaloniaTest]
    public async Task A_missing_extension_is_installed_there_at_a_click()
    {
        await using var stage = await Stage.StartAsync("computers-extension");
        byte[] package = [1, 2, 3];
        await System.IO.File.WriteAllBytesAsync(stage.App.KaraokePackage, package);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new List<byte[]>();
        stage.Studio.Problems = [s_noKaraoke];
        stage.Studio.InstallExtension = async file =>
        {
            received.Add(await System.IO.File.ReadAllBytesAsync(file));
            await release.Task;
            stage.Studio.Problems = null;
            return new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.Installed);
        };
        await stage.SelectAsync(StudioName);

        stage.Notice.Act();
        await stage.UntilAsync(() => stage.Panel.Notices is [{ } notice] && notice.Action == ExportStrings.Installing);
        stage.Notice.Act();
        Assert.That((stage.Has(s_noKaraokeText, ExportStrings.Computer_NoExtension_Install), stage.Panel.CanExport.Value), Is.EqualTo((true, false)));

        // It goes on while the panel is closed and another computer is chosen.
        await stage.SelectAsync(ExportStrings.ThisComputer);
        Assert.That(stage.Panel.CanExport.Value, Is.True);
        await stage.SelectAsync(StudioName);
        await stage.ReopenAsync();
        Assert.That(stage.Notice.Action, Is.EqualTo(ExportStrings.Installing));

        release.SetResult();
        await stage.UntilAsync(() => stage.Panel.CanExport.Value);
        Assert.That(stage.Harness.Notices, Is.Empty);
        Assert.That(received, Is.EqualTo(new[] { package }));
    }

    [AvaloniaTest]
    [TestCase("Windows 10.0.26100.0", false)]
    [TestCase("macOS 27.2.0", true)]
    public async Task FFmpeg_is_installed_there_at_a_click(string platform, bool asksForPassword)
    {
        await using var stage = await Stage.StartAsync("computers-install", platform: platform);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpeg = new ExportPanelNoticesTests.MissingFFmpeg(release.Task);
        stage.Studio.Components.Register(ffmpeg);
        stage.Studio.Problems = [new(RemoteComputerExportProblemKind.Component, ["ffmpeg"])];
        await stage.SelectAsync(StudioName);

        stage.Notice.Act();
        await stage.UntilAsync(() => ffmpeg.Installations == 1 && stage.Notice.Action == ExportStrings.Installing);
        Assert.That(stage.Notice.Text, Is.EqualTo(string.Format(ExportStrings.Computer_NoFFmpeg, StudioName)));
        // Somebody has to be at the other computer then.
        Assert.That(stage.Notice.Detail, Is.EqualTo(asksForPassword ? string.Format(ExportStrings.Computer_AsksForPassword, StudioName) : null));

        stage.Studio.Problems = null;
        release.SetResult();
        await stage.UntilAsync(() => stage.Panel.CanExport.Value);
        Assert.That(stage.Harness.Notices, Is.Empty);
    }

    [AvaloniaTest]
    public async Task What_could_not_be_installed_there_says_why()
    {
        await using var stage = await Stage.StartAsync("computers-not-installed");
        await System.IO.File.WriteAllBytesAsync(stage.App.KaraokePackage, [1]);
        var ffmpeg = new ExportPanelNoticesTests.MissingFFmpeg(Task.FromException(new IOException("The server does not answer.")));
        stage.Studio.Components.Register(ffmpeg);
        RemoteComputerExportInstallResult result = new(RemoteComputerExportInstallState.Failed);
        stage.Studio.InstallExtension = _ => Task.FromResult(result);
        stage.Studio.Problems = [s_noKaraoke];
        await stage.SelectAsync(StudioName);

        await AssertAsync(ExportStrings.Computer_ExtensionNotInstalled, ExportStrings.Computer_NoExtension_Detail, ExportStrings.Retry);
        result = new(RemoteComputerExportInstallState.Outdated);
        await AssertAsync(ExportStrings.Computer_ExtensionNotInstalled,
            string.Format(ExportStrings.Computer_Update, StudioName, BeutlApplication.Version), ExportStrings.Retry);
        result = new(RemoteComputerExportInstallState.OtherVersion, "1.1.0");
        await AssertAsync(ExportStrings.Computer_OtherVersion,
            string.Format(ExportStrings.Computer_OtherVersion_Detail, StudioName, "1.1.0", AppWithComputers.KaraokeVersion), ExportStrings.Retry);
        result = new(RemoteComputerExportInstallState.OtherVersion);
        await AssertAsync(ExportStrings.Computer_OtherVersion, null, ExportStrings.Retry);
        result = new(RemoteComputerExportInstallState.Restart);
        await AssertAsync(ExportStrings.Computer_RestartForExtension, null, null);

        // That computer is asked again when it comes back.
        await stage.Studio.StopAsync();
        await stage.UntilAsync(() => stage.Has(ExportStrings.Computer_Offline));
        await stage.Studio.StartAsync();
        await stage.UntilAsync(() => stage.Has(s_noKaraokeText));

        // The scene does without the extension that failed, and needs another one.
        await AssertAsync(ExportStrings.Computer_RestartForExtension, null, null);
        stage.Studio.Problems = [new(RemoteComputerExportProblemKind.Types, ["[Stickers]Stickers:Heart"])];
        stage.Harness.Scene.Children[0].Start.Value = MediaTime.FromSeconds(0.1);
        await stage.UntilAsync(() => stage.Has(string.Format(ExportStrings.Computer_NoExtension, "{0}", AppWithComputers.StickersName)));
        Assert.That(stage.Notice.Action, Is.EqualTo(ExportStrings.Install));

        stage.Studio.Problems = [new(RemoteComputerExportProblemKind.Component, ["ffmpeg"])];
        await stage.SelectAsync(StudioName);
        await AssertAsync(ExportStrings.Computer_FFmpegNotInstalled, ExportStrings.Computer_NoFFmpeg_Detail, ExportStrings.Retry);

        async Task AssertAsync(string text, string? detail, string? action)
        {
            stage.Notice.Act();
            // There is a notice all the time.
            await stage.UntilAsync(() => stage.Notice.Text == string.Format(text, StudioName, AppWithComputers.KaraokeName) && stage.Notice.Detail == detail);
            Assert.That((stage.Notice.Action, stage.Panel.CanExport.Value), Is.EqualTo((action, false)));
        }
    }

    // This computer only sends, so it does not have to be able to write the format.
    [AvaloniaTest]
    public async Task FFmpeg_is_needed_where_the_export_is_made()
    {
        await using var stage = await Stage.StartAsync("computers-ffmpeg");
        stage.Studio.Problems = [];
        // As without FFmpeg.
        FFmpegWorkerCodecCache.Set([CodecRecord.Default], [CodecRecord.Default]);
        var component = new ExportPanelNoticesTests.MissingFFmpeg(Task.CompletedTask);
        TestShell.Components.Register(component);
        try
        {
            await stage.Harness.SelectAsync(ExportPurpose.Editing);
            Assert.That((stage.Panel.CanExport.Value, stage.Has(ExportStrings.NeedsFFmpeg)), Is.EqualTo((false, true)));

            await stage.SelectAsync(StudioName);

            Assert.That((stage.Panel.CanExport.Value, stage.Has(ExportStrings.NeedsFFmpeg)), Is.EqualTo((true, false)), string.Join(" / ", stage.Harness.Notices));

            // What the other computer is asked for comes from the entry of the queue, which is a copy of the panel's settings.
            stage.Panel.AddToQueue();
            HeadlessTestHelpers.Settle();
            var entry = (OutputViewModel)stage.Panel.ActiveJobs.Single().Item.Context;
            RemoteComputerExportFormat format = ComputerExportFormats.Describe(entry.SelectedEncoder.Value!, entry.Controller.Value!);
            Assert.That((format.Video?.Codec, format.Audio?.Codec), Is.EqualTo(("ProRes 422", "PCM")));
        }
        finally
        {
            TestShell.Components.Unregister(component);
        }
    }

    [AvaloniaTest]
    public async Task Space_for_what_is_sent_and_for_the_export_is_needed()
    {
        await using var stage = await Stage.StartAsync("computers-space");
        // More than any drive has.
        stage.Harness.Scene.Duration.Value = MediaTime.FromSeconds(1e9);
        await stage.ReopenAsync();
        await stage.SelectAsync(StudioName);

        // This computer has no room for it either.
        ExportNoticeViewModel notice = stage.Panel.Notices[0];
        Assert.That(notice.Text, Is.EqualTo(string.Format(ExportStrings.Computer_NoSpace, StudioName)));
        Assert.That(notice.Detail, Does.Contain(" GB"));
        Assert.That(stage.Panel.CanExport.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task A_computer_that_is_in_another_network_cannot_be_used()
    {
        await using var stage = await Stage.StartAsync("computers-network", route: static () => new RemoteContentRoute
        {
            OnlyAddress = System.Net.IPAddress.Loopback,
            CanDial = false,
            DialTimeout = TimeSpan.FromMilliseconds(50),
            ListenTimeout = TimeSpan.FromMilliseconds(50),
        });

        await stage.SelectAsync(StudioName);
        Assert.That(stage.Harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.Computer_NotReached, StudioName) }));
        Assert.That((stage.Notice.Detail, stage.Notice.Action), Is.EqualTo((ExportStrings.Computer_NotReached_Detail, ExportStrings.Retry)));
        Assert.That(stage.Panel.CanExport.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task The_panel_follows_a_computer_that_goes_and_comes_back()
    {
        await using var stage = await Stage.StartAsync("computers-offline");
        await stage.SelectAsync(StudioName);

        await stage.Studio.StopAsync();
        await stage.UntilAsync(() => stage.Has(ExportStrings.Computer_Offline, ExportStrings.Computer_Offline_Detail));
        Assert.That(stage.Panel.CanExport.Value, Is.False);

        await stage.Studio.StartAsync();
        await stage.UntilAsync(() => stage.Panel.CanExport.Value);
        Assert.That((stage.Harness.Notices, stage.Panel.ComputerName.Value), Is.EqualTo((Array.Empty<string>(), StudioName)));

        // The export would only wait there, so the next one starts out here.
        await stage.Studio.StopAsync();
        await stage.UntilAsync(() => !stage.Panel.CanExport.Value);
        await stage.ReopenAsync();
        Assert.That((stage.Panel.ComputerName.Value, stage.Panel.CanExport.Value), Is.EqualTo((ExportStrings.ThisComputer, true)));

        await stage.Studio.StartAsync();
        await stage.App.WaitUntilSeenAsync(stage.Studio);
        await stage.ReopenAsync();
        Assert.That(stage.Panel.ComputerName.Value, Is.EqualTo(StudioName));
    }

    [AvaloniaTest]
    public async Task An_entry_opens_with_its_computer()
    {
        await using var stage = await Stage.StartAsync("computers-edit");
        await stage.SelectAsync(StudioName);
        await stage.Harness.AddSoundAsync("there.mp3");
        stage.Panel.ShowExport();
        await stage.SelectAsync(ExportStrings.ThisComputer);
        await stage.Harness.AddSoundAsync("here.mp3");

        stage.Job("there.mp3").Edit();
        await stage.Harness.SettleAsync();
        Assert.That((stage.Panel.ComputerName.Value, stage.Panel.FileName.Value), Is.EqualTo((StudioName, "there.mp3")));
        stage.Job("here.mp3").Edit();
        await stage.Harness.SettleAsync();
        Assert.That((stage.Panel.ComputerName.Value, stage.Panel.FileName.Value), Is.EqualTo((ExportStrings.ThisComputer, "here.mp3")));

        // Each entry is one of its own to the other computer.
        stage.Job("there.mp3").Edit();
        await stage.Harness.SettleAsync();
        Guid before = stage.Job("there.mp3").Item.Elsewhere!.Id;
        stage.Panel.AddToQueue();
        Assert.That(stage.Job("there.mp3").Item.Elsewhere!.Id, Is.Not.EqualTo(before));
        Assert.That(stage.Panel.ActiveJobs.Select(job => job.Title.Value), Is.EqualTo(new[] { "there.mp3", "here.mp3" }));
    }

    // ---- while it is exported

    [AvaloniaTest]
    public async Task Stopping_it_stops_the_other_computer()
    {
        await using var stage = await Stage.StartAsync("computers-stop");
        await stage.StartExportAsync();

        stage.Panel.ActiveJobs.Single().Stop();
        await stage.Harness.WaitUntilIdleAsync();

        ExportJobViewModel job = stage.Panel.PastJobs.Single();
        Assert.That((job.Status.Value, job.CanRetry.Value), Is.EqualTo((ExportStrings.Stopped, true)));
        await stage.UntilAsync(() => stage.Studio.Outputs.Count == 0 && !Directory.EnumerateFileSystemEntries(stage.Studio.ExportsDirectory).Any());
        await stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(stage.App.SentDirectory).Any());
        Assert.That(System.IO.File.Exists(stage.Harness.PathOf(File)), Is.False);

        stage.StudioEncoder.Release = Task.CompletedTask;
        job.Export();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task Stopping_it_on_the_other_computer_is_told_here()
    {
        await using var stage = await Stage.StartAsync("computers-stopped");
        await stage.StartExportAsync();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        IRunningOutput there = stage.Studio.Outputs.Single();
        Assert.That((there.Name, there.Computer), Is.EqualTo((File, string.Format(ExportStrings.FromComputer, AppWithComputers.Name))));

        there.Stop();
        await stage.Harness.WaitUntilIdleAsync();

        ExportJobViewModel job = stage.Panel.PastJobs.Single();
        Assert.That((job.IsFailed.Value, job.Status.Value), Is.EqualTo((true, string.Format(ExportStrings.Computer_Stopped, StudioName))));
        await stage.UntilAsync(() => TestShell.Editor.RunningOutputs.Value.IsEmpty && !notifications.All.IsEmpty);
        Assert.That(notifications.All.Select(notification => notification.Message), Is.EqualTo(new[] { job.Status.Value }), "once, by the export or by its queue");
        Assert.That(stage.Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Failed));
    }

    [AvaloniaTest]
    public async Task A_failure_there_is_told_with_what_the_other_computer_says()
    {
        await using var stage = await Stage.StartAsync("computers-failure");
        stage.StudioEncoder.Failure = new InvalidOperationException("The encoder is broken.");
        await stage.SelectAsync(StudioName);
        stage.Panel.Export();
        await stage.Harness.WaitUntilIdleAsync();

        ExportJobViewModel job = stage.Panel.PastJobs.Single();
        Assert.That((job.IsFailed.Value, job.Status.Value, job.Detail.Value), Is.EqualTo(
            (true, string.Format(ExportStrings.Computer_Failed, StudioName), "The encoder is broken.")));

        stage.StudioEncoder.Failure = null;
        job.Export();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task It_goes_on_while_the_two_cannot_hear_each_other()
    {
        await using var stage = await Stage.StartAsync("computers-cut");
        TaskCompletionSource release = await stage.StartExportAsync();
        ExportJobViewModel job = stage.Panel.ActiveJobs.Single();
        double ratio = job.Ratio.Value;

        stage.App.Others.Relay.Refuse = true;
        await stage.App.Others.Relay.DropAllAsync();
        await stage.UntilAsync(() => job.IsCutOff.Value);
        Assert.That((job.Status.Value, job.Ratio.Value), Is.EqualTo((StudioName + ExportFormat.Separator + ExportStrings.Reconnecting, ratio)));
        release.SetResult();
        await stage.UntilAsync(() => stage.StudioEncoder.Encoded.Count == 1);

        stage.App.Others.Relay.Refuse = false;
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    // The other computer has what it made, so it is not made again.
    [AvaloniaTest]
    public async Task An_export_that_found_no_place_here_goes_on_in_another_folder()
    {
        await using var stage = await Stage.StartAsync("computers-folder");
        Directory.CreateDirectory(stage.Harness.PathOf(File));
        await stage.SelectAsync(StudioName);
        stage.Panel.Export();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsFailed.Value, Is.True);

        string other = Path.Combine(stage.Harness.Folder, "other");
        Directory.CreateDirectory(other);
        stage.Panel.ExportTo(stage.Panel.PastJobs.Single().Item, other);
        await stage.Harness.WaitUntilIdleAsync();

        Assert.That(stage.Panel.PastJobs.Single().Item.Result?.File, Is.EqualTo(Path.Combine(other, File)));
        Assert.That(stage.StudioEncoder.Encoded, Has.Count.EqualTo(1));
    }

    // ---- without the scene, and without Beutl

    [AvaloniaTest]
    public async Task It_goes_on_when_its_project_closes_and_is_in_the_queue_again_after_that()
    {
        await using var stage = await Stage.StartAsync("computers-close");
        TaskCompletionSource release = await stage.StartExportAsync();
        Guid id = stage.Panel.ActiveJobs.Single().Item.Elsewhere!.Id;

        // Nothing here needs the project any more, so it closes without a question. Nor its files, as on a drive that is taken out.
        await TestReset.ResetShellAsync();
        System.IO.File.Delete(stage.Media);
        await stage.ReopenProjectAsync();
        await stage.UntilAsync(() => stage.Panel.ActiveJobs.Any(job => job.IsRunning.Value));
        Assert.That(stage.Panel.ActiveJobs.Single().Item.Elsewhere!.Id, Is.EqualTo(id));
        Assert.That((stage.Panel.HasOthers.Value, stage.Panel.ButtonState.Value), Is.EqualTo((false, ExportButtonState.Running)));

        release.SetResult();
        await stage.Harness.WaitUntilIdleAsync();
        Assert.That((stage.Panel.PastJobs.Single().IsCompleted.Value, stage.StudioEncoder.Encoded.Count), Is.EqualTo((true, 1)));
        Assert.That(System.IO.File.Exists(stage.Harness.PathOf(File)), Is.True);
    }

    // The queue that closes has saved its entries by then.
    [AvaloniaTest]
    public async Task One_that_ends_while_its_project_closes_is_told_to_the_next_queue()
    {
        await using var stage = await Stage.StartAsync("computers-close-end");
        TaskCompletionSource release = await stage.StartExportAsync();
        SentExport export = stage.App.Exports.Find(stage.Panel.ActiveJobs.Single().Item.Elsewhere!.Id)!;
        release.SetResult();
        // Without giving the queue a chance to hear of it.
        Assert.That(SpinWait.SpinUntil(() => export.Completion.IsCompleted, TestLimits.Hang), Is.True);
        stage.Panel.Dispose();

        await TestReset.ResetShellAsync();
        await stage.ReopenProjectAsync();
        await stage.UntilAsync(() => stage.Panel.PastJobs.Count == 1);
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task What_was_made_while_Beutl_was_closed_is_received_by_the_next_start([Values] bool opensAtOnce)
    {
        await using var stage = await Stage.StartAsync("computers-restart");
        TaskCompletionSource release = await stage.StartExportAsync();

        await TestReset.ResetShellAsync();
        await stage.App.StopServiceAsync();
        release.SetResult();
        await stage.UntilAsync(() => stage.StudioEncoder.Encoded.Count == 1 && stage.Studio.Outputs.Count == 0);
        Assert.That(System.IO.File.Exists(stage.Harness.PathOf(File)), Is.False);

        await stage.App.StartServiceAsync();
        if (!opensAtOnce) await stage.UntilAsync(() => System.IO.File.Exists(stage.Harness.PathOf(File)) && TestShell.Editor.RunningOutputs.Value.IsEmpty);
        await stage.ReopenProjectAsync();
        await stage.UntilAsync(() => stage.Panel.PastJobs.Count == 1 && !stage.Panel.IsQueueRunning.Value);

        ExportJobViewModel job = stage.Panel.PastJobs.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((job.IsCompleted.Value, job.Item.Result!.Computer), Is.EqualTo((true, StudioName)), job.Status.Value);
            Assert.That(new FileInfo(stage.Harness.PathOf(File)).Length, Is.EqualTo(1000));
            Assert.That(stage.Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Completed));
            Assert.That(stage.StudioEncoder.Encoded, Has.Count.EqualTo(1));
        }

        await stage.UntilAsync(() => !Directory.EnumerateFileSystemEntries(stage.App.SentDirectory).Any());
        // It is told once.
        await stage.ReopenProjectAsync();
        Assert.That(stage.Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Idle));
        await stage.Harness.OpenPanelAsync();
        Assert.That(stage.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
    }

    // The app with one other computer, and the panel of a scene with a sound, set to export that sound.
    private sealed class Stage : IAsyncDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("beutl-export-elsewhere-").FullName;

        public AppWithComputers App { get; private set; } = null!;

        public LinkedComputer Studio { get; private set; } = null!;

        public PanelEncoder StudioEncoder { get; } = new();

        public ExportPanelHarness Harness { get; private set; } = null!;

        public ExportPanelViewModel Panel => Harness.Panel;

        public string Media => Path.Combine(_folder, "sound.wav");

        public string ProjectFile { get; private set; } = "";

        public ExportNoticeViewModel Notice => Panel.Notices.Single();

        public (string Name, string? Detail, bool IsSelected)[] Menu
            => [.. Panel.GetComputers().Select(computer => (computer.Name, computer.Detail, computer.IsSelected))];

        public static async Task<Stage> StartAsync(
            string name, bool withStudio = true, bool isLinked = true, Func<RemoteContentRoute>? route = null, string platform = "Windows 10.0.26100.0")
        {
            var stage = new Stage { App = await AppWithComputers.StartAsync(route?.Invoke()) };
            if (withStudio) stage.Studio = await stage.App.AddAsync(StudioName, stage.StudioEncoder, isLinked, route?.Invoke(), platform);
            TestShell.EnsureDecoder<WaveDecoderInfo>();
            (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name, duration: MediaTime.FromSeconds(1));
            stage.ProjectFile = project.Uri!.LocalPath;
            ComputerExportHostTests.WriteSound(stage.Media);
            await TestShell.AddElementAsync(editor, () => new SourceSound { Source = { Value = ComputerExportHostTests.OpenSound(stage.Media) } },
                MediaTime.Zero, MediaTime.FromSeconds(1));
            stage.Harness = ExportPanelHarness.Attach(editor);
            await stage.Harness.OpenPanelAsync();
            await stage.Harness.NameSoundAsync(File);
            return stage;
        }

        public async Task UntilAsync(Func<bool> condition)
        {
            try
            {
                await HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang);
            }
            catch (TimeoutException)
            {
                string rows = string.Join(" / ", Panel.ActiveJobs.Concat(Panel.PastJobs).Select(job => $"{job.Status.Value} {job.Ratio.Value:0.00}"));
                Assert.Fail($"It did not happen. Notices: {string.Join(" / ", Harness.Notices)}. Rows: {rows}. Studio: {StudioEncoder.Started} started, {Studio?.Outputs.Count} there.");
            }
        }

        public void Select(string name) => Panel.GetComputers().Single(computer => computer.Name == name).Select();

        public async Task SelectAsync(string name)
        {
            Select(name);
            await Harness.SettleAsync();
        }

        public bool Has(string text, string? detail = null)
            => Panel.Notices.Any(notice => notice.Text == string.Format(text, StudioName) && (detail is null || notice.Detail == detail));

        public ExportJobViewModel Job(string file) => Panel.ActiveJobs.Concat(Panel.PastJobs).Single(job => job.Title.Value == file);

        // Exports on the studio, which stands still half way.
        public async Task<TaskCompletionSource> StartExportAsync()
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            StudioEncoder.Release = release.Task;
            await SelectAsync(StudioName);
            Panel.Export();
            await UntilAsync(() => Panel.ActiveJobs.Any(job => job.Ratio.Value > 0.5));
            return release;
        }

        public async Task ReopenAsync()
        {
            Panel.Close();
            await Harness.OpenPanelAsync();
        }

        // The project with its scene, as after it was closed.
        public async Task ReopenProjectAsync()
        {
            ExportPanelHarness.RemoveEncoders();
            EditViewModel editor = await TestShell.ReopenAsync(ProjectFile);
            string folder = Harness.Folder;
            Harness = ExportPanelHarness.Attach(editor);
            Preferences.Default.Set("Export.Folder", folder);
            _ = Panel;
            HeadlessTestHelpers.Settle();
        }

        public async ValueTask DisposeAsync()
        {
            StudioEncoder.Release = Task.CompletedTask;
            Harness?.Dispose();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
            await App.DisposeAsync();
            Directory.Delete(_folder, recursive: true);
        }
    }
}
