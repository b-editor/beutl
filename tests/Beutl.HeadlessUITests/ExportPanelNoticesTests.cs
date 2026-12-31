using System.Diagnostics.CodeAnalysis;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;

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

    [AvaloniaTest]
    public async Task A_sound_file_that_cannot_be_opened_is_named_and_stops_the_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-sound", seconds: 2, filled: 0);
        string file = harness.PathOf("sound.wav");
        File.WriteAllText(file, "not a sound");
        await AddSourcesAndSettleAsync(harness, [file], video: false);

        string expected = string.Format(ExportStrings.UnopenableMedia, "sound.wav");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.False);
            Assert.That(harness.Notices, Is.EqualTo(new[] { expected }));
            Assert.That(harness.Panel.Notices.Single().Action, Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task A_video_file_that_cannot_be_opened_is_named_and_stops_the_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-video", seconds: 2, filled: 0);
        string file = harness.PathOf("movie.mp4");
        File.WriteAllText(file, "not a movie");
        await AddSourcesAndSettleAsync(harness, [file], video: true);

        Assert.That((harness.Panel.CanExport.Value, harness.Notices.Single()),
            Is.EqualTo((false, string.Format(ExportStrings.UnopenableMedia, "movie.mp4"))));
    }

    [AvaloniaTest]
    public async Task A_sound_file_that_a_decoder_opens_gives_no_notice()
    {
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-openable-sound", seconds: 2, filled: 0);
        string file = harness.PathOf("good.wav");
        WriteWave(file);
        await AddSourcesAndSettleAsync(harness, [file], video: false);

        Assert.That((harness.Panel.CanExport.Value, harness.Panel.Notices.Count), Is.EqualTo((true, 0)));
    }

    [AvaloniaTest]
    [TestCase(2)]
    [TestCase(5)]
    public async Task Several_files_that_cannot_be_opened_are_told_up_to_three_with_the_rest_counted(int count)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync($"notice-unopenable-many-{count}", seconds: 2, filled: 0);
        string[] names = [.. Enumerable.Range(1, count).Select(number => $"{number:00}.wav")];
        string[] files = [.. names.Select(harness.PathOf)];
        foreach (string file in files) File.WriteAllText(file, "not a sound");
        await AddSourcesAndSettleAsync(harness, files, video: false);

        string[] expected = count > 3
            ? [.. names.Take(3).Select(name => string.Format(ExportStrings.UnopenableMedia, name)),
                string.Format(ExportStrings.UnopenableMediaMore, count - 3)]
            : [.. names.Select(name => string.Format(ExportStrings.UnopenableMedia, name))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.False);
            Assert.That(harness.Notices, Is.EqualTo(expected));
        }
    }

    [AvaloniaTest]
    public async Task A_missing_file_and_one_that_cannot_be_opened_give_one_notice_each()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-missing-unopenable", seconds: 2, filled: 0);
        string bad = harness.PathOf("bad.wav");
        string gone = harness.PathOf("gone.wav");
        File.WriteAllText(bad, "not a sound");
        await AddSourcesAndSettleAsync(harness, [bad, gone], video: false);

        string missing = string.Format(ExportStrings.MissingMedia, 1);
        string unopenable = string.Format(ExportStrings.UnopenableMedia, "bad.wav");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.False);
            Assert.That(harness.Notices, Is.EqualTo(new[] { missing, unopenable }));
        }
    }

    [AvaloniaTest]
    public async Task A_bad_element_outside_the_exported_range_gives_no_notice()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-outside", seconds: 7, filled: 0);
        string file = harness.PathOf("outside.wav");
        File.WriteAllText(file, "not a sound");
        int version = harness.Panel.SceneVersion.Value;
        await TestShell.AddElementAsync(harness.Editor, () => MissingSound(file),
            MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.SceneVersion.Value > version, TestLimits.Hang);
        await harness.SettleAsync();
        Assert.That(harness.Notices.Contains(string.Format(ExportStrings.UnopenableMedia, "outside.wav")), Is.True);

        harness.Panel.RangeEnd.Value = 0.4;
        await harness.SettleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_disabled_bad_element_gives_no_notice()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-disabled", seconds: 2, filled: 0);
        string file = harness.PathOf("disabled.wav");
        File.WriteAllText(file, "not a sound");
        ElementAddResult result = await TestShell.AddElementAsync(harness.Editor, () => MissingSound(file),
            MediaTime.Zero, MediaTime.FromSeconds(2));
        result.Elements[0].IsEnabled.Value = false;
        harness.Panel.RangeEnd.Value = 0.9;
        await harness.SettleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_muted_bad_element_gives_no_notice()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-muted", seconds: 2, filled: 0);
        string file = harness.PathOf("muted.wav");
        File.WriteAllText(file, "not a sound");
        ElementAddResult result = await TestShell.AddElementAsync(harness.Editor, () => MissingSound(file),
            MediaTime.Zero, MediaTime.FromSeconds(2));
        int zIndex = result.Elements[0].ZIndex.Value;
        harness.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = zIndex }, IsAudioMuted = { Value = true } });
        harness.Panel.RangeEnd.Value = 0.9;
        await harness.SettleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task A_bad_element_that_the_format_does_not_use_gives_no_notice()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-unused", seconds: 2, filled: 0);
        string file = harness.PathOf("movie.mp4");
        File.WriteAllText(file, "not a movie");
        await AddSourcesAndSettleAsync(harness, [file], video: true);

        await harness.SelectAsync(ExportPurpose.Audio);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task Replacing_a_bad_file_with_a_good_one_clears_the_notice_at_the_next_check()
    {
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-unopenable-replace", seconds: 2, filled: 0);
        string file = harness.PathOf("sound.wav");
        File.WriteAllText(file, "not a sound");
        await AddSourcesAndSettleAsync(harness, [file], video: false);
        string notice = string.Format(ExportStrings.UnopenableMedia, "sound.wav");
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Notices.Contains(notice), TestLimits.Hang);

        WriteWave(file);
        harness.Panel.RangeEnd.Value = 0.9;
        await harness.SettleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices.Contains(notice), Is.False);
            Assert.That(harness.Notices, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task Disabling_a_hanging_sound_allows_a_new_sound_to_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-hanging", seconds: 10, filled: 0);
        harness.Panel.Close();
        string held = harness.PathOf("held.auditgate");
        string good = harness.PathOf("good.auditgate");
        File.WriteAllText(held, "held");
        File.WriteAllText(good, "good");
        var first = await TestShell.AddElementAsync(harness.Editor, () => MissingSound(held),
            MediaTime.Zero, MediaTime.FromSeconds(2));
        var second = await TestShell.AddElementAsync(harness.Editor, () => MissingSound(good),
            MediaTime.Zero, MediaTime.FromSeconds(2), layer: 1);
        second.Elements[0].IsEnabled.Value = false;
        await harness.Editor.WaitForMissingMediaAsync();
        var gate = new CancelGate();
        TestShell.Decoders.Register(gate);
        try
        {
            harness.Panel.Toggle();
            await HeadlessTestHelpers.WaitUntilAsync(() => gate.OpenCount == 1, TestLimits.Hang);
            for (int i = 1; i <= 5; i++)
            {
                Task old = harness.Panel.Checking;
                harness.Panel.RangeEnd.Value = 1 - i * 0.05;
                await old.WaitAsync(TestLimits.Hang);
                await HeadlessTestHelpers.WaitUntilAsync(() => MediaCheck.WaitingForOpeningForTest > 0 || gate.OpenCount > 1,
                    TestLimits.Hang);
                Assert.That(gate.OpenCount, Is.EqualTo(1));
            }

            first.Elements[0].IsEnabled.Value = false;
            second.Elements[0].IsEnabled.Value = true;
            await HeadlessTestHelpers.WaitUntilAsync(() => gate.OpenCount == 2, TestLimits.Hang);
            await harness.SettleAsync();
            Assert.That(harness.Panel.CanExport.Value, Is.True);
            Assert.That(harness.Notices, Is.Empty);
        }
        finally
        {
            gate.Release();
            TestShell.Decoders.Unregister(gate);
        }
    }

    [AvaloniaTest]
    public async Task A_newer_check_stops_the_check_it_replaced_from_opening_files()
    {
        var gate = new CancelGate();
        try
        {
            using ExportPanelHarness harness = await OpenBlockedCheckAsync("notice-cancel-replaced", gate);
            Task old = harness.Panel.Checking;
            harness.Panel.RangeEnd.Value = 0.4;
            gate.Release();
            await old.WaitAsync(TestLimits.Hang);
            await harness.SettleAsync();
            await WaitForChecksToEndAsync();

            Assert.That(gate.OpenCount, Is.EqualTo(4), "The replaced check kept opening files.");
        }
        finally
        {
            gate.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(gate);
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_panel_stops_its_check_from_opening_files()
    {
        var gate = new CancelGate();
        try
        {
            using ExportPanelHarness harness = await OpenBlockedCheckAsync("notice-cancel-closed", gate);
            Task old = harness.Panel.Checking;
            harness.Panel.Close();
            gate.Release();
            await old.WaitAsync(TestLimits.Hang);
            await WaitForChecksToEndAsync();

            Assert.That(gate.OpenCount, Is.EqualTo(4), "The check of the closed panel kept opening files.");
        }
        finally
        {
            gate.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(gate);
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_panel_stops_its_check_from_opening_refused_files()
    {
        var gate = new CancelGate(refuses: true);
        try
        {
            using ExportPanelHarness harness = await OpenBlockedCheckAsync("notice-cancel-closed-refused", gate);
            Task old = harness.Panel.Checking;
            harness.Panel.Close();
            gate.Release();
            await old.WaitAsync(TestLimits.Hang);
            await WaitForChecksToEndAsync();

            Assert.That(gate.OpenCount, Is.EqualTo(4), "The check of the closed panel kept opening refused files.");
        }
        finally
        {
            gate.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(gate);
        }
    }

    [AvaloniaTest]
    public async Task A_newer_check_waits_for_the_openings_of_the_check_it_replaced()
    {
        var gate = new LimitGate();
        try
        {
            using ExportPanelHarness harness = await OpenBlockedLimitCheckAsync("notice-limit", gate);
            Task old = harness.Panel.Checking;
            // All six files stay in the range, and all are good.
            harness.Panel.RangeEnd.Value = 0.95;
            Task next = harness.Panel.Checking;
            await HeadlessTestHelpers.WaitUntilAsync(
                () => MediaCheck.WaitingForOpeningForTest > 0 || MediaCheck.WaitingForPlaceForTest > 0 || gate.Peak > MediaCheck.MaxDecoders || next.IsCompleted,
                TestLimits.Hang, "The newer check did not reach the shared limit.");

            gate.Release();
            await old.WaitAsync(TestLimits.Hang);
            await harness.SettleAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gate.Peak, Is.LessThanOrEqualTo(MediaCheck.MaxDecoders), "More than four files were opened at once.");
                Assert.That(harness.Panel.CanExport.Value, Is.True, "The export was turned off for good files.");
                Assert.That(harness.Notices, Is.Empty, "A good file was named as bad.");
            }
        }
        finally
        {
            gate.Release();
            TestShell.Decoders.Unregister(gate);
        }
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(6)]
    public async Task A_panel_opened_again_keeps_the_export_off_while_it_checks_new_sounds(int added)
    {
        var decoder = new HoldingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync($"notice-reopen-added-{added}", seconds: 2, filled: 0);
            await AddSourcesAndSettleAsync(harness, [WriteSound(harness, "before.holdgate", "good")], video: false);
            Assert.That(harness.Panel.CanExport.Value, Is.True, "The first check passed.");

            harness.Panel.Close();
            // The last of them in the order of their paths cannot be opened.
            for (int i = 0; i < added; i++)
                await AddSoundAsync(harness, WriteSound(harness, $"n{i}.holdgate", i == added - 1 ? "bad" : "good"), layer: i + 1);
            await harness.Editor.WaitForMissingMediaAsync();

            decoder.Hold();
            harness.Panel.Toggle();
            await WaitUntilOpeningAsync();
            Assert.That(harness.Panel.CanExport.Value, Is.False, "The export was on while a new file was checked.");

            decoder.Release();
            await harness.SettleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Panel.CanExport.Value, Is.False);
                Assert.That(harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.UnopenableMedia, $"n{added - 1}.holdgate") }));
            }
        }
        finally
        {
            decoder.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task A_sound_added_while_the_panel_is_open_keeps_the_export_off_while_it_is_checked()
    {
        var decoder = new HoldingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-added-open", seconds: 2, filled: 0);
            await AddSourcesAndSettleAsync(harness, [WriteSound(harness, "before.holdgate", "good")], video: false);
            Assert.That(harness.Panel.CanExport.Value, Is.True, "The first check passed.");

            decoder.Hold();
            await AddSoundAsync(harness, WriteSound(harness, "after.holdgate", "bad"), layer: 1);
            await WaitUntilOpeningAsync();
            Assert.That(harness.Panel.CanExport.Value, Is.False, "The export was on while a new file was checked.");

            decoder.Release();
            await harness.SettleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Panel.CanExport.Value, Is.False);
                Assert.That(harness.Notices, Is.EqualTo(new[] { string.Format(ExportStrings.UnopenableMedia, "after.holdgate") }));
            }
        }
        finally
        {
            decoder.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_file_replaced_while_the_panel_is_closed_is_checked_before_the_export_is_on(bool becomesBad)
    {
        var decoder = new HoldingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync($"notice-replaced-{becomesBad}", seconds: 2, filled: 0);
            string file = WriteSound(harness, "sound.holdgate", becomesBad ? "good" : "bad");
            await AddSourcesAndSettleAsync(harness, [file], video: false);
            Assert.That(harness.Panel.CanExport.Value, Is.EqualTo(becomesBad));

            harness.Panel.Close();
            File.WriteAllText(file, becomesBad ? "bad" : "good");
            decoder.Hold();
            harness.Panel.Toggle();
            await WaitUntilOpeningAsync();
            Assert.That(harness.Panel.CanExport.Value, Is.False, "The export was on while a replaced file was checked.");

            decoder.Release();
            await harness.SettleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Panel.CanExport.Value, Is.EqualTo(!becomesBad));
                Assert.That(harness.Notices, Is.EqualTo(becomesBad
                    ? [string.Format(ExportStrings.UnopenableMedia, "sound.holdgate")]
                    : Array.Empty<string>()));
            }
        }
        finally
        {
            decoder.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task A_panel_opened_again_during_a_check_keeps_the_export_off_until_the_same_file_is_checked()
    {
        var decoder = new HoldingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-reopen-checking", seconds: 2, filled: 0);
            await AddSourcesAndSettleAsync(harness, [WriteSound(harness, "before.holdgate", "good")], video: false);
            harness.Panel.Close();
            await AddSoundAsync(harness, WriteSound(harness, "after.holdgate", "good"), layer: 1);
            await harness.Editor.WaitForMissingMediaAsync();

            decoder.Hold();
            harness.Panel.Toggle();
            await WaitUntilOpeningAsync();
            // The check of the closed panel still opens the file, and the next one waits for it.
            harness.Panel.Close();
            harness.Panel.Toggle();
            await HeadlessTestHelpers.WaitUntilAsync(() => MediaCheck.WaitingForOpeningForTest > 0, TestLimits.Hang,
                "The second check did not wait for the file.");
            Assert.That(harness.Panel.CanExport.Value, Is.False, "The export was on while a new file was checked.");

            decoder.Release();
            await harness.SettleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Panel.CanExport.Value, Is.True);
                Assert.That(harness.Notices, Is.Empty);
            }
        }
        finally
        {
            decoder.Release();
            await WaitForChecksToEndAsync();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task The_export_stays_on_while_files_that_opened_before_are_checked_again()
    {
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-remembered", seconds: 2, filled: 0);
        string file = harness.PathOf("good.wav");
        WriteWave(file);
        await AddSourcesAndSettleAsync(harness, [file], video: false);
        Assert.That(harness.Panel.CanExport.Value, Is.True);

        var seen = new List<bool>();
        using IDisposable watching = harness.Panel.CanExport.Subscribe(seen.Add);
        harness.Panel.Close();
        harness.Panel.Toggle();
        await harness.SettleAsync();
        harness.Panel.RangeEnd.Value = 0.9;
        await harness.SettleAsync();
        int version = harness.Panel.SceneVersion.Value;
        await TestShell.AddElementAsync(harness.Editor, () => new RectShape { Width = { Value = 200 }, Height = { Value = 100 } },
            MediaTime.Zero, MediaTime.FromSeconds(2), layer: 1);
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.SceneVersion.Value > version, TestLimits.Hang);
        await harness.SettleAsync();

        Assert.That(seen, Is.EqualTo(new[] { true }), "The export went off and on again.");
    }

    private static string WriteSound(ExportPanelHarness harness, string name, string content)
    {
        string path = harness.PathOf(name);
        File.WriteAllText(path, content);
        return path;
    }

    private static Task<ElementAddResult> AddSoundAsync(ExportPanelHarness harness, string path, int layer)
        => TestShell.AddElementAsync(harness.Editor, () => MissingSound(path), MediaTime.Zero, MediaTime.FromSeconds(2), layer: layer);

    // Until a check opens a file.
    private static Task WaitUntilOpeningAsync()
        => HeadlessTestHelpers.WaitUntilAsync(() => MediaCheck.FreePlacesForTest < MediaCheck.MaxDecoders, TestLimits.Hang,
            "No check opened a file.");

    // The work of a check goes on after the panel has stopped waiting for it, and only its end says what it opens.
    private static Task WaitForChecksToEndAsync()
        => HeadlessTestHelpers.WaitUntilAsync(() => ExportSourceValidator.RunningChecksForTest == 0, TestLimits.Hang,
            "The checks did not end.");

    // Reads its sound files, but not those that say "bad". While it is held, openings wait.
    private sealed class HoldingDecoder : IDecoderInfo
    {
        private readonly ManualResetEventSlim _gate = new(true);

        public string Name => nameof(HoldingDecoder);

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [".holdgate"];

        public void Hold() => _gate.Reset();

        public void Release() => _gate.Set();

        public MediaReader? Open(string file, MediaOptions options)
        {
            // File thumbnails probe in the background, as files enter the scene.
            if (options.IsBackground) return null;

            if (!_gate.Wait(TestLimits.Hang)) throw new TimeoutException("The holding decoder was not released.");
            return File.ReadAllText(file) == "bad" ? null : new CancelGateReader();
        }
    }

    private static async Task<ExportPanelHarness> OpenBlockedLimitCheckAsync(string name, LimitGate gate)
    {
        ExportPanelHarness harness = await ExportPanelHarness.OpenAsync(name, seconds: 10, filled: 0);
        harness.Panel.Close();
        for (int i = 0; i < 6; i++)
        {
            string file = harness.PathOf($"g{i}.limitgate");
            File.WriteAllText(file, "good");
            string path = file;
            await TestShell.AddElementAsync(harness.Editor, () => MissingSound(path),
                MediaTime.FromSeconds(5), MediaTime.FromSeconds(2), layer: i);
        }

        await harness.Editor.WaitForMissingMediaAsync();
        TestShell.Decoders.Register(gate);
        harness.Panel.Toggle();
        await gate.FourStarted.Task.WaitAsync(TestLimits.Hang);
        return harness;
    }

    private static async Task<ExportPanelHarness> OpenBlockedCheckAsync(string name, CancelGate gate)
    {
        ExportPanelHarness harness = await ExportPanelHarness.OpenAsync(name, seconds: 10, filled: 0);
        harness.Panel.Close();
        for (int i = 0; i < 10; i++)
        {
            string file = harness.PathOf($"g{i}.auditgate");
            File.WriteAllText(file, "good");
            string path = file;
            await TestShell.AddElementAsync(harness.Editor, () => MissingSound(path),
                MediaTime.FromSeconds(5), MediaTime.FromSeconds(2), layer: i);
        }

        // The missing-media scan probes every new source after the edits settle; let it finish before the gate decoder opens files.
        await harness.Editor.WaitForMissingMediaAsync();
        TestShell.Decoders.Register(gate);
        harness.Panel.Toggle();
        await gate.FourStarted.Task.WaitAsync(TestLimits.Hang);
        return harness;
    }

    private sealed class LimitGate : IDecoderInfo
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _opens;
        private int _active;
        private int _peak;

        public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Peak => Volatile.Read(ref _peak);

        public string Name => nameof(LimitGate);

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [".limitgate"];

        public void Release() => _gate.Set();

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (options.IsBackground) return null;

            int opens = Interlocked.Increment(ref _opens);
            int active = Interlocked.Increment(ref _active);
            int seen;
            while ((seen = Volatile.Read(ref _peak)) < active
                   && Interlocked.CompareExchange(ref _peak, active, seen) != seen)
            {
            }

            try
            {
                if (opens == 4) FourStarted.TrySetResult();
                if (active > MediaCheck.MaxDecoders) return null;
                if (!_gate.Wait(TestLimits.Hang)) throw new TimeoutException("The limit gate was not released.");
                return new CancelGateReader();
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    internal sealed class CancelGate(bool refuses = false) : IDecoderInfo
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _opens;

        public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int OpenCount => Volatile.Read(ref _opens);

        public string Name => nameof(CancelGate);

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [".auditgate"];

        public void Release() => _gate.Set();

        public MediaReader? Open(string file, MediaOptions options)
        {
            // File thumbnails probe in the background, as files enter the scene; only the panel's check is held here.
            if (options.IsBackground) return null;

            int count = Interlocked.Increment(ref _opens);
            if (count == 4) FourStarted.TrySetResult();
            if (Path.GetFileName(file) != "good.auditgate" && !_gate.Wait(TestLimits.Hang))
                throw new TimeoutException("The cancel gate was not released.");
            return refuses ? null : new CancelGateReader();
        }
    }

    private sealed class CancelGateReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo => throw new NotSupportedException();

        public override AudioStreamInfo AudioInfo => new("gate", Rational.Zero, 48000, 2);

        public override bool HasVideo => false;

        public override bool HasAudio => true;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }

    private static async Task AddSourcesAndSettleAsync(ExportPanelHarness harness, IEnumerable<string> paths, bool video)
    {
        int version = harness.Panel.SceneVersion.Value;
        int layer = 0;
        foreach (string path in paths)
        {
            string file = path;
            bool isVideo = video;
            await TestShell.AddElementAsync(harness.Editor,
                () => isVideo ? MissingVideo(file) : MissingSound(file),
                MediaTime.Zero, MediaTime.FromSeconds(2), layer: layer++);
        }

        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.SceneVersion.Value > version, TestLimits.Hang);
        await harness.SettleAsync();
    }

    private static void WriteWave(string path)
    {
        const int rate = 44100;
        int length = rate;
        using var writer = new BinaryWriter(File.Create(path));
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
    }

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
