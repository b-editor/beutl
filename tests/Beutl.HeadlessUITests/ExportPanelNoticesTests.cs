using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// What the export panel (#6191) tells before an export starts, and what the user can do about it there.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelNoticesTests
{
    [AvaloniaTest]
    public async Task An_export_that_nothing_is_wrong_with_has_no_notice()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-none");

        Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Count), Is.EqualTo((true, 0)));
    }

    [AvaloniaTest]
    public async Task A_file_without_a_name_cannot_be_exported()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-name");

        foreach (string name in new[] { "", "  ", ".mp4" })
        {
            harness.Panel.FileName.Value = "before.mp4";
            await harness.SettleAsync();
            harness.Panel.FileName.Value = name;
            Assert.That(harness.Panel.CanExport.Value, Is.False, "At once, as the button could be next.");
            await harness.SettleAsync();
            Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((false, ExportStrings.FileNameInvalid)), $"'{name}'");
        }

        harness.Panel.FileName.Value = "a.mp4";
        await harness.SettleAsync();
        Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Count), Is.EqualTo((true, 0)));

        // Not even the systems that take the most characters take this one.
        harness.Panel.FileName.Value = "1/2.mp4";
        await harness.SettleAsync();
        harness.Panel.CompleteName();
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single(), harness.Panel.FileName.Value),
            Is.EqualTo((false, SettingsStrings.The_following_characters_are_not_allowed, "1/2.mp4")));
    }

    // It is looked at again while the panel is open.
    [AvaloniaTest]
    public async Task An_empty_scene_has_nothing_to_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-empty", filled: 0);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((false, ExportStrings.SceneEmpty)));

        await TestShell.AddElementAsync(harness.Editor, () => new RectShape(), MediaTime.Zero, harness.Scene.Duration.Value);

        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.CanExport.Value, TestLimits.Hang);
        Assert.That(harness.Panel.Notices, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_format_that_no_encoder_writes_cannot_be_exported()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-encoder");

        ExportPanelHarness.RemoveEncoders();
        await harness.SelectAsync(ExportPurpose.X);

        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((false, ExportStrings.NoEncoder)));
    }

    [AvaloniaTest]
    public async Task Missing_media_stops_the_export_of_the_part_that_shows_it()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-missing", filled: 5);
        await TestShell.AddElementAsync(harness.Editor, () =>
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(harness.PathOf("gone.mov")));
            return new Graphics.SourceVideo { Source = { Value = source } };
        }, MediaTime.FromSeconds(5), MediaTime.FromSeconds(5));
        string text = string.Format(ExportStrings.MissingMedia, 1);
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Notices.Contains(text), TestLimits.Hang);
        Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Single(notice => notice.Text == text).Action), Is.EqualTo((false, ExportStrings.Relink)));

        harness.Panel.RangeEnd.Value = 0.4;
        await harness.SettleAsync();
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    public async Task Missing_media_ending_on_the_rounded_up_start_frame_does_not_block_export()
    {
        var rate = new Rational(30);
        MediaTime start = Frames(1.7, rate);
        MediaTime duration = MediaTime.FromSeconds(5);
        using ExportPanelHarness harness = await OpenSceneAtAsync("notice-missing-round-up", rate, start, duration);
        await TestShell.AddElementAsync(harness.Editor, () => MissingVideo(harness.PathOf("gone-before.mov")),
            MediaTime.Zero, MediaTime.FromFrames(2, rate), layer: 1);
        await harness.OpenPanelAsync();

        string text = string.Format(ExportStrings.MissingMedia, 1);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((true, false)));

        await TestShell.AddElementAsync(harness.Editor, () => MissingVideo(harness.PathOf("gone-at-start.mov")),
            MediaTime.FromFrames(2, rate), MediaTime.FromFrames(2, rate), layer: 2);
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Notices.Contains(text), TestLimits.Hang);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((false, true)));
    }

    [AvaloniaTest]
    public async Task Missing_media_ending_on_the_rounded_up_subrange_start_does_not_block_export()
    {
        var rate = new Rational(30);
        MediaTime start = Frames(0.7, rate);
        MediaTime duration = MediaTime.FromFrames(30, rate);
        using ExportPanelHarness harness = await OpenSceneAtAsync("notice-missing-subrange-up", rate, start, duration);
        await TestShell.AddElementAsync(harness.Editor, () => MissingVideo(harness.PathOf("gone.mov")),
            MediaTime.Zero, MediaTime.FromFrames(2, rate), layer: 1);
        await harness.OpenPanelAsync();

        string text = string.Format(ExportStrings.MissingMedia, 1);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((false, true)));

        harness.Panel.RangeStart.Value = 1.0 / 30.0;
        await harness.SettleAsync();
        Assert.That(harness.Panel.Draft.Value.Range.Value?.Start, Is.EqualTo(Frames(1.7, rate)));
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    public async Task Missing_media_on_the_rounded_down_start_frame_blocks_export()
    {
        var rate = new Rational(30);
        MediaTime start = Frames(1.4, rate);
        MediaTime duration = MediaTime.FromSeconds(5);
        using ExportPanelHarness harness = await OpenSceneAtAsync("notice-missing-round-down", rate, start, duration);
        await TestShell.AddElementAsync(harness.Editor, () => MissingVideo(harness.PathOf("gone.mov")),
            MediaTime.Zero, Frames(1.3, rate), layer: 1);
        await harness.OpenPanelAsync();

        string text = string.Format(ExportStrings.MissingMedia, 1);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((false, true)));
    }

    [AvaloniaTest]
    public async Task Missing_audio_follows_the_rounded_export_start()
    {
        var rate = new Rational(30);
        MediaTime start = Frames(1.7, rate);
        MediaTime duration = MediaTime.FromSeconds(5);
        using ExportPanelHarness harness = await OpenSceneAtAsync("notice-missing-audio-round", rate, start, duration);
        await TestShell.AddElementAsync(harness.Editor, () => MissingSound(harness.PathOf("gone.wav")),
            MediaTime.Zero, MediaTime.FromFrames(2, rate), layer: 1);
        await harness.OpenPanelAsync();
        await harness.SelectAsync(ExportPurpose.Audio);

        string text = string.Format(ExportStrings.MissingMedia, 1);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((true, false)));

        int version = harness.Panel.SceneVersion.Value;
        Element soundElement = harness.Scene.Children.Single(element => element.Objects.OfType<SourceSound>().Any());
        soundElement.Length.Value = Frames(1.3, rate);
        harness.Scene.Start.Value = Frames(1.4, rate);
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.SceneVersion.Value > version, TestLimits.Hang);
        await harness.SettleAsync();

        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((false, true)));
    }

    [AvaloniaTest]
    public async Task A_scene_shorter_than_a_frame_keeps_its_raw_start_for_missing_media()
    {
        var rate = new Rational(30);
        MediaTime start = Frames(0.5, rate);
        MediaTime duration = Frames(0.6, rate);
        using ExportPanelHarness harness = await OpenSceneAtAsync("notice-missing-short-scene", rate, start, duration);
        await TestShell.AddElementAsync(harness.Editor, () => MissingVideo(harness.PathOf("gone.mov")),
            Frames(0.5, rate), Frames(0.4, rate), layer: 1);
        await harness.OpenPanelAsync();

        string text = string.Format(ExportStrings.MissingMedia, 1);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Contains(text)), Is.EqualTo((false, true)));
    }

    [AvaloniaTest]
    public async Task An_empty_end_can_be_left_out()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-end", seconds: 20, filled: 12.5);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((true, string.Format(ExportStrings.EmptyEnd, "8 s"))));

        await harness.ActOnAsync(ExportStrings.ExcludeFromRange);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(12.5))));
            Assert.That(harness.Panel.RangeEnd.Value, Is.EqualTo(0.625).Within(0.001));
            Assert.That(harness.Panel.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_name_that_is_taken_can_get_a_number()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-same");
        File.WriteAllText(harness.PathOf("movie.mp4"), "");
        File.WriteAllText(harness.PathOf("movie 2.mp4"), "");

        harness.Panel.FileName.Value = "movie.mp4";
        await harness.SettleAsync();
        // Replacing the file is what the user may want.
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((true, ExportStrings.SameName)));
        await harness.ActOnAsync(ExportStrings.AddNumber);

        Assert.That((harness.Panel.FileName.Value, harness.Panel.Notices.Count), Is.EqualTo(("movie 3.mp4", 0)));
    }

    [AvaloniaTest]
    public async Task A_name_that_is_in_the_queue_can_get_a_number()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-queued");
        await harness.AddSoundAsync("song.mp3");
        await harness.SettleAsync();
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((true, ExportStrings.SameNameInQueue)));

        await harness.ActOnAsync(ExportStrings.AddNumber);
        Assert.That((harness.Panel.FileName.Value, harness.Panel.Notices.Count), Is.EqualTo(("song 2.mp3", 0)));

        // The next export takes the place of the entry whose settings are open.
        harness.Panel.ActiveJobs.Single().Edit();
        await harness.SettleAsync();
        Assert.That((harness.Panel.FileName.Value, harness.Panel.Notices.Count), Is.EqualTo(("song.mp3", 0)));
    }

    // It keeps its place, unlike one that waits, and its file is replaced later.
    [AvaloniaTest]
    public async Task A_name_that_the_running_export_has_is_like_that_of_a_file()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-running");
        TaskCompletionSource release = harness.Hold();
        await harness.AddSoundAsync("song.mp3");
        harness.Panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();

        await harness.NameSoundAsync("song.mp3");
        Assert.That(harness.Notices, Is.EqualTo(new[] { ExportStrings.SameName }));

        harness.Panel.AddToQueue();
        Assert.That(harness.Panel.ActiveJobs.Select(job => job.State), Is.EqualTo(new[] { ExportJobState.Running, ExportJobState.Added }));
        release.SetResult();
        await harness.WaitUntilIdleAsync();
    }

    [AvaloniaTest]
    [TestCase("X", 200, nameof(ExportStrings.TooLongForX), "2:20", 140)]
    [TestCase("Gif", 60, nameof(ExportStrings.LongGif), "0:15", 15)]
    [TestCase("Discord", 600, nameof(ExportStrings.LowQualityForLength), "1:00", 60)]
    public async Task A_video_that_is_too_long_for_its_purpose_can_be_shortened(string purpose, double seconds, string text, string length, double limit)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-long", seconds: seconds);
        await harness.SelectAsync(Enum.Parse<ExportPurpose>(purpose));
        string expected = string.Format(typeof(ExportStrings).GetProperty(text)!.GetValue(null) as string ?? "", "10:00");
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((true, expected)));

        await harness.ActOnAsync(string.Format(ExportStrings.ShortenTo, length));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.Range.Value?.Duration, Is.EqualTo(MediaTime.FromSeconds(limit)));
            Assert.That(harness.Panel.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_file_that_may_not_fit_on_the_disk_is_told_of()
    {
        // About 50 TB.
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-space");
        harness.Video.Bitrate.Value = 2_000_000_000;
        harness.Scene.Children[0].Length.Value = harness.Scene.Duration.Value = MediaTime.FromSeconds(200_000);

        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.Notices.Count > 0, TestLimits.Hang);

        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()[..45]), Is.EqualTo((true, ExportStrings.NotEnoughSpace[..45])));
    }

    [AvaloniaTest]
    public async Task Supersampling_beyond_what_can_be_rendered_stops_the_export_and_says_so()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-supersampling", width: 5000, height: 48);
        harness.Panel.Draft.Value.SupersampleFactor.Value = 4;
        await harness.SettleAsync();
        string? warning = harness.Panel.Draft.Value.SupersampleWarning.Value;
        Assert.That(warning, Is.Not.Null);
        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()), Is.EqualTo((false, warning)));

        harness.Panel.Draft.Value.SupersampleFactor.Value = 1;
        await harness.SettleAsync();
        Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Count), Is.EqualTo((true, 0)));
    }

    [AvaloniaTest]
    public async Task FFmpeg_can_be_installed_from_the_panel()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg");
        var installation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var component = new MissingFFmpeg(installation.Task);
        RuntimeComponentInstaller[] others = [.. TestShell.Components.Installers.Where(installer => installer.Component.Id == component.Id)];
        Assume.That(others, Is.Empty);
        TestShell.Components.Register(component);
        try
        {
            await harness.SelectAsync(ExportPurpose.Gif);
            ExportNoticeViewModel notice = harness.Panel.Notices.Single();
            Assert.That((harness.Panel.CanExport.Value, notice.Text, notice.Action, notice.IsWarning),
                Is.EqualTo((false, ExportStrings.NeedsFFmpeg, ExportStrings.Install, false)));

            // The purposes that need no FFmpeg go on without it.
            await harness.SelectAsync(ExportPurpose.Mp4);
            Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Count), Is.EqualTo((true, 0)));

            await harness.SelectAsync(ExportPurpose.Gif);
            await harness.ActOnAsync(ExportStrings.Install);
            Assert.That(harness.Panel.Notices.Single().Action, Is.EqualTo(ExportStrings.Installing));
            harness.Panel.Notices.Single().Act();

            installation.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.CanExport.Value, TestLimits.Hang);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Panel.Notices, Is.Empty);
                Assert.That(component.Installations, Is.EqualTo(1));
                Assert.That(harness.Panel.Purpose.Value, Is.EqualTo(ExportPurpose.Gif));
            }
        }
        finally
        {
            installation.TrySetResult();
            TestShell.Components.Unregister(component);
        }
    }

    // The end of an installation changes nothing of what was set, whether it has put FFmpeg there or failed (#6345). Without
    // FFmpeg a codec stands for its name alone, and has its own once FFmpeg is there.
    [AvaloniaTest]
    public async Task Installing_FFmpeg_keeps_what_was_set()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg-keeps");
        using SavedPreset preset = await SavedPreset.CreateAsync(harness);
        var random = new Random(6345);
        // The one that is on show when the installation ends can be another than the one that asked for it, and needs none then.
        foreach ((string shown, bool isAnother) in new[] { ("Gif", false), ("Editing", false), (Preset, false), ("Gif", true), ("Editing", true), (Preset, true), ("Mp4", true) })
            foreach (bool succeeds in new[] { true, false })
            {
                using var computer = new WithoutFFmpeg();
                await ChooseAsync(harness, !isAnother ? shown : shown == "Gif" ? "Editing" : "Gif");
                if (isAnother)
                {
                    await computer.InstallAsync(harness);
                    await ChooseAsync(harness, shown);
                }

                // All of them, or some of them where the purpose was changed meanwhile.
                (string Name, Action Make)[] changes = [.. Changes(harness, shown).Where(_ => !isAnother || random.Next(2) == 0)];
                foreach ((string _, Action make) in changes) make();
                await harness.SettleAsync();
                if (!isAnother) await computer.InstallAsync(harness);

                string which = $"{shown}{(isAnother ? " chosen while it installs" : "")}, {(succeeds ? "installed" : "failed")}, "
                               + string.Join(", ", changes.Select(change => change.Name));
                OutputViewModel draft = harness.Panel.Draft.Value;
                string before = SettingsOf(draft).ToJsonString();
                string rows = RowsOf(harness);
                (CodecRecord video, CodecRecord audio) = CodecsOf(harness);
                if (succeeds) computer.Succeed();
                else computer.Fail();
                await computer.UntilFollowedAsync(harness, which);

                (CodecRecord videoNow, CodecRecord audioNow) = CodecsOf(harness);
                bool canExport = succeeds || shown == "Mp4";
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(harness.Panel.Draft.Value, Is.SameAs(draft), which);
                    Assert.That(SettingsOf(harness.Panel.Draft.Value).ToJsonString(), Is.EqualTo(before), which);
                    Assert.That(RowsOf(harness), Is.EqualTo(rows), which);
                    Assert.That(harness.Panel.CanExport.Value, Is.EqualTo(canExport), which);
                    Assert.That(harness.Panel.Notices.Select(notice => notice.Action),
                        Is.EqualTo(canExport ? [] : new[] { ExportStrings.Install }), which);
                    if (succeeds)
                    {
                        Assert.That((videoNow.LongName, audioNow.LongName), Is.EqualTo((ListedName(video), ListedName(audio))), which);
                    }
                    else
                    {
                        Assert.That(videoNow, Is.SameAs(video), which);
                        Assert.That(audioNow, Is.SameAs(audio), which);
                    }
                }
            }
    }

    // What nobody changed is what a choice gives once FFmpeg is there, also for a preset, which was applied without it.
    [AvaloniaTest]
    public async Task What_was_left_alone_is_as_a_choice_gives_it_once_FFmpeg_is_installed([Values] bool incomplete)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg-fresh");
        using SavedPreset preset = await SavedPreset.CreateAsync(harness);
        foreach (string purpose in new[] { "Gif", "Editing", Preset })
        {
            using var computer = new WithoutFFmpeg();
            await ChooseAsync(harness, purpose);
            // Of the user's own, and not what a choice gives.
            harness.Panel.Draft.Value.SupersampleFactor.Value = 4;
            await harness.ActOnAsync(ExportStrings.Install);
            computer.Succeed(incomplete);
            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.CanExport.Value, TestLimits.Hang, purpose);
            await harness.SettleAsync();
            Assert.That(harness.Panel.Draft.Value.SupersampleFactor.Value, Is.EqualTo(4), purpose);

            harness.Panel.Draft.Value.SupersampleFactor.Value = 1;
            await harness.SettleAsync();
            string installed = DescribeAll(harness);
            await ChooseAsync(harness, purpose);
            Assert.That(installed, Is.EqualTo(DescribeAll(harness)), purpose);
        }
    }

    // The page of details can be open while the installation ends. It shows the draft, with the codecs that it lists.
    [AvaloniaTest]
    public async Task The_open_details_keep_what_was_set_in_them_once_FFmpeg_is_installed()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg-details");
        using var computer = new WithoutFFmpeg();
        await harness.SelectAsync(ExportPurpose.Editing);
        await computer.InstallAsync(harness);
        harness.Panel.ShowDetails();
        KeyFramesOf(harness.Panel.Details.Value!).Text.Value = "5";
        (CodecRecord video, CodecRecord audio) = CodecsOf(harness);
        // By their names alone, as the box of each shows them.
        Assert.That((video.LongName, audio.LongName), Is.EqualTo(("prores_ks", "pcm_s16le")));

        computer.Succeed();
        // The check of the key frames can find FFmpeg there before the panel has heard that the installation ended.
        await computer.UntilFollowedAsync(harness);

        ExportDetailsViewModel details = harness.Panel.Details.Value!;
        (video, audio) = CodecsOf(harness);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(details.Output, Is.SameAs(harness.Panel.Draft.Value));
            Assert.That((video.LongName, audio.LongName), Is.EqualTo(("ProRes", "PCM")));
            Assert.That((KeyFramesOf(details).Text.Value, harness.Video.KeyframeRate.Value), Is.EqualTo(("5", 5)));
        }

        static ExportTextFieldViewModel KeyFramesOf(ExportDetailsViewModel details)
            => details.Video.OfType<ExportTextFieldViewModel>().Single(field => field.Name == ExportStrings.KeyframeInterval);
    }

    // What an entry of the queue brought is the user's too, also a codec in place of the one that the purpose gives.
    [AvaloniaTest]
    public async Task An_entry_that_was_opened_without_FFmpeg_keeps_its_codec_once_FFmpeg_is_installed()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg-entry");
        await harness.SelectAsync(ExportPurpose.Editing);
        ((FFmpegVideoEncoderSettings)harness.Video).Codec.Value = CodecRecord.Find(VideoCodecChoicesProvider.GetChoices(), "libx265");
        await harness.SettleAsync();
        harness.Panel.AddToQueue();

        using var computer = new WithoutFFmpeg();
        harness.Panel.ActiveJobs.Single().Edit();
        await harness.SettleAsync();
        await harness.ActOnAsync(ExportStrings.Install);
        computer.Succeed();
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.CanExport.Value, TestLimits.Hang);

        (CodecRecord video, CodecRecord audio) = CodecsOf(harness);
        ExportChoiceViewModel background = harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.Background);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((video.LongName, audio.LongName), Is.EqualTo(("H.265", "PCM")));
            // Its row says nothing of a codec that is not the one it gave.
            Assert.That(background.Options.Any(option => option.IsSelected.Value), Is.False);
        }
    }

    // The panel can be closed while FFmpeg is installed, and the scene changed meanwhile. It is followed all the same.
    [AvaloniaTest]
    public async Task A_scene_that_changed_while_FFmpeg_was_installed_is_followed()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-ffmpeg-scene");
        using var computer = new WithoutFFmpeg();
        await harness.SelectAsync(ExportPurpose.Editing);
        // Its own size is that of the scene until another is typed.
        await harness.ChooseAsync(ExportStrings.FrameSize, ExportStrings.Custom);
        harness.Panel.Draft.Value.SupersampleFactor.Value = 2;
        await harness.ActOnAsync(ExportStrings.Install);
        harness.Panel.Close();
        harness.Scene.FrameSize.Value = new PixelSize(1280, 720);

        computer.Succeed();
        await HeadlessTestHelpers.WaitUntilAsync(() => CodecsOf(harness).Video.LongName == "ProRes", TestLimits.Hang);
        await harness.OpenPanelAsync();

        Assert.That((harness.Video.DestinationSize.Value, harness.Panel.Draft.Value.SupersampleFactor.Value),
            Is.EqualTo((new PixelSize(1280, 720), 2)));
    }

    private const string Preset = "HEVC in HDR";

    // Chooses a purpose by its name, or the preset.
    private static async Task ChooseAsync(ExportPanelHarness harness, string purpose)
    {
        if (purpose != Preset)
        {
            await harness.SelectAsync(Enum.Parse<ExportPurpose>(purpose));
            return;
        }

        // From a purpose, as a preset that is chosen already is not applied again.
        await harness.SelectAsync(ExportPurpose.Mp4);
        harness.Panel.Presets.Selected.Value = harness.Panel.Presets.Options.Single(option => option.Text == Preset);
        await harness.SettleAsync();
    }

    // What a user can set of the picture and of the sound: what the rows decide and what they do not, and an option of a row.
    private static IEnumerable<(string Name, Action Make)> Changes(ExportPanelHarness harness, string purpose)
    {
        (string Row, string Option)[] rows = purpose switch
        {
            "Gif" => [(ExportStrings.FrameSize, ExportStrings.Large), (ExportStrings.FrameRate, "24 fps")],
            "Editing" => [(ExportStrings.Background, ExportStrings.Transparent), (ExportStrings.FrameSize, "720p")],
            Preset => [(ExportStrings.FrameSize, "1080p"), (ExportStrings.Loudness, ExportFormat.Number(-14))],
            _ => [(ExportStrings.Quality, ExportStrings.High), (ExportStrings.Loudness, ExportFormat.Number(-14))],
        };
        foreach ((string row, string option) in rows)
            yield return (option, () => harness.Panel.Choices.Single(choice => choice.Name == row).Options.Single(item => item.Text == option).Select());

        // A purpose with a loudness has a limit of the peaks too.
        if (rows.Any(item => item.Row == ExportStrings.Loudness))
            yield return ("peak limit", () => harness.Panel.Draft.Value.PeakLimit.Value = -3);

        yield return ("supersampling", () => harness.Panel.Draft.Value.SupersampleFactor.Value = 2);
        yield return ("size", () => harness.Video.DestinationSize.Value = new PixelSize(640, 360));
        yield return ("frame rate", () => harness.Video.FrameRate.Value = new Rational(12));
        yield return ("bit rate", () => harness.Video.Bitrate.Value = 12_345_000);
        yield return ("key frames", () => harness.Video.KeyframeRate.Value = 5);
        yield return ("sample rate", () => harness.Audio.SampleRate.Value = 44100);
        yield return ("channels", () => harness.Audio.SetChannels(1));
        yield return ("audio bit rate", () => harness.Audio.Bitrate.Value = 99_000);
        // The encoder of MP4 is not FFmpeg's.
        if (harness.Video is not FFmpegVideoEncoderSettings video || harness.Audio is not FFmpegAudioEncoderSettings audio) yield break;

        yield return ("pixel format", () => video.Format.Value = FFPixelFormat.YUV420P10LE);
        yield return ("options", () => video.Options.Value.Add(new AdditionalOption("quant_mat", "proxy")));
        yield return ("container options", () => video.ContainerOptions.Value.Add(new AdditionalOption("movflags", "+faststart")));
        yield return ("color range", () => video.ColorRange.Value = FFColorRange.JPEG);
        yield return ("sample format", () => audio.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.S32);
        // Without FFmpeg this is all that can be picked.
        yield return ("default sound codec", () => audio.Codec.Value = CodecRecord.Default);
    }

    // Everything that the draft would export with. It saves the codecs by their names.
    private static JsonObject SettingsOf(OutputViewModel draft)
    {
        var json = new JsonObject();
        draft.WriteToJson(json);
        return json;
    }

    private static string RowsOf(ExportPanelHarness harness)
        => string.Join(", ", harness.Panel.Choices.Select(
            choice => $"{choice.Name}: {choice.Options.SingleOrDefault(option => option.IsSelected.Value)?.Text}, {choice.IsUsed.Value}"));

    // The settings, the names of the codecs, the rows and what comes out.
    private static string DescribeAll(ExportPanelHarness harness)
    {
        JsonObject settings = SettingsOf(harness.Panel.Draft.Value);
        RemoveIds(settings);
        (CodecRecord video, CodecRecord audio) = CodecsOf(harness);
        return $"{settings.ToJsonString()}\n{video.LongName}, {audio.LongName}\n{RowsOf(harness)}\n{harness.Panel.Summary.Value}";

        // Each object that is saved has one of its own.
        static void RemoveIds(JsonNode? node)
        {
            if (node is JsonObject json)
            {
                json.Remove("Id");
                foreach ((_, JsonNode? child) in json) RemoveIds(child);
            }
            else if (node is JsonArray array)
            {
                foreach (JsonNode? item in array) RemoveIds(item);
            }
        }
    }

    private static (CodecRecord Video, CodecRecord Audio) CodecsOf(ExportPanelHarness harness)
        => harness.Video is FFmpegVideoEncoderSettings video && harness.Audio is FFmpegAudioEncoderSettings audio
            ? (video.Codec.Value, audio.Codec.Value)
            : (CodecRecord.Default, CodecRecord.Default);

    // As FFmpeg, once installed, calls the codec that stood for its name.
    private static string ListedName(CodecRecord codec)
        => CodecRecord.Find(VideoCodecChoicesProvider.GetChoices().Concat(AudioCodecChoicesProvider.GetChoices()), codec.Name).LongName;

    private static async Task<ExportPanelHarness> OpenSceneAtAsync(string name, Rational rate, MediaTime start, MediaTime duration)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            name, 1920, 1080, (int)rate.Numerator, 48000, duration);
        scene.Start.Value = start;
        await TestShell.AddElementAsync(
            editor, () => new RectShape { Width = { Value = 200 }, Height = { Value = 100 } }, MediaTime.Zero, start + duration);
        return ExportPanelHarness.Attach(editor);
    }

    private static Graphics.SourceVideo MissingVideo(string path)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        return new Graphics.SourceVideo { Source = { Value = source } };
    }

    private static SourceSound MissingSound(string path)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        return new SourceSound { Source = { Value = source } };
    }

    private static MediaTime Frames(double frames, Rational rate)
        => new((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * frames));

    // A computer without FFmpeg, where only the default codec is listed until FFmpeg has been installed.
    private sealed class WithoutFFmpeg : IDisposable
    {
        private readonly TaskCompletionSource _installation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MissingFFmpeg _component;
        private readonly AsyncVoidContext _panel = new();

        public WithoutFFmpeg()
        {
            _component = new MissingFFmpeg(_installation.Task);
            Assume.That(TestShell.Components.Installers.Where(installer => installer.Component.Id == _component.Id), Is.Empty);
            TestShell.Components.Register(_component);
            FFmpegWorkerCodecCache.Set([CodecRecord.Default], [CodecRecord.Default]);
        }

        // Clicks Install in the notice, as the user does.
        public async Task InstallAsync(ExportPanelHarness harness)
        {
            ExportNoticeViewModel notice = harness.Panel.Notices.Single(item => item.Action == ExportStrings.Install);
            _panel.Run(notice.Act);
            Assert.That(_panel.HasEnded, Is.False, "The panel did not begin to install.");
            await harness.SettleAsync();
        }

        // Until the panel has done what it does at the end of that installation, and has looked again. Neither a check nor a notice
        // need show that: a purpose without FFmpeg has no notice, and checks that end at once share one completed Task.
        public async Task UntilFollowedAsync(ExportPanelHarness harness, string? which = null)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => _panel.HasEnded, TestLimits.Hang, which);
            await harness.SettleAsync();
        }

        public void Succeed(bool incomplete = false)
        {
            if (incomplete)
                FFmpegWorkerCodecCache.Set([CodecRecord.Default, new CodecRecord("libx264", "H.264")], [CodecRecord.Default, new CodecRecord("aac", "AAC")]);
            else
                ExportPanelHarness.ListCodecs();
            _installation.SetResult();
        }

        public void Fail() => _installation.SetException(new IOException("The download failed."));

        public void Dispose()
        {
            _installation.TrySetResult();
            TestShell.Components.Unregister(_component);
        }
    }

    // The panel installs in an async method that returns nothing to await. Such a method tells the context that it was begun on
    // when it has ended.
    private sealed class AsyncVoidContext : SynchronizationContext
    {
        private SynchronizationContext? _test;
        private int _begun;
        private int _ended;

        public bool HasEnded => _begun > 0 && _begun == _ended;

        public void Run(Action action)
        {
            _test = Current!;
            SetSynchronizationContext(this);
            try
            {
                action();
            }
            finally
            {
                SetSynchronizationContext(_test);
            }
        }

        public override void OperationStarted() => _begun++;

        public override void OperationCompleted() => _ended++;

        public override void Post(SendOrPostCallback d, object? state) => _test!.Post(d, state);

        public override void Send(SendOrPostCallback d, object? state) => _test!.Send(d, state);
    }

    // A preset of HEVC in HDR with FFmpeg, at another size and rate than the scene's and with mono sound, until the test ends.
    private sealed class SavedPreset(IOutputPresetStore presets, OutputPresetItem[] before) : IDisposable
    {
        public static async Task<SavedPreset> CreateAsync(ExportPanelHarness harness)
        {
            var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
            var saved = new SavedPreset(presets, [.. presets.Items]);
            harness.Panel.Draft.Value.SelectedEncoder.Value = harness.Panel.Draft.Value.Encoders.OfType<FFmpegControlledEncodingExtension>().Single();
            var video = (FFmpegVideoEncoderSettings)harness.Video;
            video.SetDynamicRange(VideoDynamicRange.Hdr10);
            video.DestinationSize.Value = new PixelSize(1280, 720);
            video.FrameRate.Value = new Rational(60);
            harness.Audio.SetChannels(1);
            harness.Audio.SampleRate.Value = 44100;
            harness.Panel.SavePreset(Preset);
            await harness.SettleAsync();
            return saved;
        }

        public void Dispose()
        {
            foreach (OutputPresetItem item in presets.Items.Except(before).ToArray()) presets.Items.Remove(item);
            presets.SaveItems();
        }
    }

    // Stands for FFmpeg on a machine that does not have it.
    internal sealed class MissingFFmpeg(Task installation) : RuntimeComponent
    {
        private volatile bool _isInstalled;

        public int Installations;

        public override string Id => "ffmpeg";

        public override string DisplayName => "FFmpeg";

        public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
            => Task.FromResult(_isInstalled ? new RuntimeComponentInfo("8.0", "ffmpeg") : null);

        public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Installations);
            await installation.WaitAsync(cancellationToken);
            _isInstalled = true;
        }
    }
}
