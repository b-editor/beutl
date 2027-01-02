using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;

namespace Beutl.HeadlessUITests;

// What the choices of the export panel (#6191) mean for the encoder.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelSettingsTests
{
    [AvaloniaTest]
    public async Task An_mp4_starts_as_the_scene_is_and_takes_other_sizes_of_its_shape()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-mp4", frameRate: 24, sampleRate: 44100);
        PixelSize first = harness.Video.DestinationSize.Value;
        int standard = harness.Video.Bitrate.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.SelectedEncoder.Value, Is.SameAs(harness.Encoder), "The encoder of the system goes before FFmpeg.");
            Assert.That(first, Is.EqualTo(new PixelSize(1920, 1080)));
            Assert.That(Selected(harness, ExportStrings.FrameSize), Is.EqualTo("1080p"));
            Assert.That(harness.Video.FrameRate.Value, Is.EqualTo(new Rational(24)));
            Assert.That(harness.Audio.SampleRate.Value, Is.EqualTo(44100));
            Assert.That(harness.Panel.Draft.Value.Range.Value, Is.Null);
            Assert.That(harness.Panel.CanExport.Value, Is.True);
        }

        await harness.ChooseAsync(ExportStrings.FrameSize, "4K");
        Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(3840, 2160)));
        await harness.ChooseAsync(ExportStrings.FrameSize, "720p");
        Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1280, 720)));
        await harness.ChooseAsync(ExportStrings.FrameSize, "1080p");
        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.High);
        Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(standard * 2).Within(1000));
    }

    [AvaloniaTest]
    public async Task The_shorter_side_of_a_portrait_scene_gives_the_size_its_name()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-portrait", 1080, 1920);

        await harness.ChooseAsync(ExportStrings.FrameSize, "720p");

        Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(720, 1280)));
    }

    // Of a scene whose size is none of the usual ones, no option but its own is chosen.
    [AvaloniaTest]
    public async Task A_scene_of_another_size_starts_with_its_own()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-own-size", 1000, 500);

        ExportChoiceViewModel size = harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.FrameSize);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1000, 500)));
            Assert.That(Selected(harness, ExportStrings.FrameSize), Is.EqualTo(ExportStrings.Custom));
            Assert.That(((ExportTextFieldViewModel)size.Custom!).Text.Value, Is.EqualTo("1000 × 500"));
        }
    }

    [AvaloniaTest]
    public async Task A_size_and_a_limit_are_typed_under_their_rows()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-typed");
        await harness.ChooseAsync(ExportStrings.FrameSize, ExportStrings.Custom);
        ExportTextFieldViewModel size = CustomField(harness, ExportStrings.FrameSize);

        size.Text.Value = "1441x1081";
        Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1440, 1080)));
        size.Text.Value = "as large as it gets";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1440, 1080)));
            Assert.That(size.Text.Value, Is.EqualTo("1440 × 1080"));
        }

        await harness.SelectAsync(ExportPurpose.Discord);
        await harness.ChooseAsync(ExportStrings.SizeLimit, ExportStrings.Custom);
        CustomField(harness, ExportStrings.SizeLimit).Text.Value = "4.5";
        Assert.That(harness.Panel.Draft.Value.SizeLimit, Is.EqualTo((long)(4.5 * 1024 * 1024)));
    }

    [AvaloniaTest]
    public async Task YouTube_gets_the_bit_rates_that_it_recommends()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-youtube", frameRate: 24);
        await harness.SelectAsync(ExportPurpose.YouTube);
        ExportChoiceViewModel rates = harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.FrameRate);

        var bitrates = new List<int>();
        foreach (string size in new[] { "1080p", "1440p", "4K" })
        {
            await harness.ChooseAsync(ExportStrings.FrameSize, size);
            bitrates.Add(harness.Video.Bitrate.Value);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rates.Options.Select(option => option.Text), Is.EqualTo(new[] { "24 fps", "30 fps", "60 fps" }));
            Assert.That(Selected(harness, ExportStrings.FrameRate), Is.EqualTo("24 fps"));
            Assert.That(bitrates, Is.EqualTo(new[] { 8_000_000, 16_000_000, 40_000_000 }));
        }

        await harness.ChooseAsync(ExportStrings.FrameRate, "60 fps");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Video.FrameRate.Value, Is.EqualTo(new Rational(60)));
            Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(60_000_000));
            Assert.That(harness.Video.KeyframeRate.Value, Is.EqualTo(30), "Half a second.");
        }

        // The rate of the scene is one of the options, so that they change with it. The one that was chosen stays.
        await harness.ChooseAsync(ExportStrings.FrameRate, "30 fps");
        harness.Scene.FrameRate.Value = new Rational(60);
        await WaitForSceneAsync(harness);
        Assert.That((Selected(harness, ExportStrings.FrameRate), harness.Video.FrameRate.Value), Is.EqualTo(("30 fps", new Rational(30))));
        await harness.ChooseAsync(ExportStrings.FrameRate, "60 fps");
        harness.Scene.FrameRate.Value = new Rational(25);
        await WaitForSceneAsync(harness);
        Assert.That((Selected(harness, ExportStrings.FrameRate), harness.Video.FrameRate.Value), Is.EqualTo(("60 fps", new Rational(60))));
        await harness.ChooseAsync(ExportStrings.FrameRate, "25 fps");
        harness.Scene.FrameRate.Value = new Rational(50);
        await WaitForSceneAsync(harness);
        Assert.That((Selected(harness, ExportStrings.FrameRate), harness.Video.FrameRate.Value), Is.EqualTo(("50 fps", new Rational(50))));
    }

    // MP3 and the sites take two channels, and the encoders of the systems write no more than six as AAC.
    [AvaloniaTest]
    [TestCase(SpeakerLayout.Mono, 1, 96_000, 128_000, 1, 96_000, 1, 96_000)]
    [TestCase(SpeakerLayout.Stereo, 2, 192_000, 384_000, 2, 128_000, 2, 192_000)]
    [TestCase(SpeakerLayout.Surround51, 6, 576_000, 512_000, 2, 128_000, 2, 192_000)]
    [TestCase(SpeakerLayout.Surround71, 6, 576_000, 512_000, 2, 128_000, 2, 192_000)]
    public async Task The_sound_has_the_channels_that_the_purpose_takes(
        SpeakerLayout layout, int channels, int forMp4, int forYouTube, int discordChannels, int forDiscord, int mp3Channels, int forMp3)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-channels");
        if (harness.Scene.ChannelLayout.Value != layout)
        {
            harness.Scene.ChannelLayout.Value = layout;
            await WaitForSceneAsync(harness);
        }

        (int, int) mp4 = Sound();
        await harness.SelectAsync(ExportPurpose.YouTube);
        (int, int) youTube = Sound();
        await harness.SelectAsync(ExportPurpose.Discord);
        (int, int) discord = Sound();
        await harness.SelectAsync(ExportPurpose.Audio);
        (int, int) mp3 = Sound();
        await harness.ChooseAsync(ExportStrings.Format, "WAV");
        int wav = Sound().Item1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((mp4, youTube), Is.EqualTo(((channels, forMp4), (channels, forYouTube))));
            Assert.That((discord, mp3), Is.EqualTo(((discordChannels, forDiscord), (mp3Channels, forMp3))));
            Assert.That(wav, Is.EqualTo(harness.Scene.GetChannelLayout().ChannelCount));
        }

        (int, int) Sound() => (harness.Audio.Channels.Value, harness.Audio.Bitrate.Value);
    }

    [AvaloniaTest]
    public async Task The_sound_gets_the_closest_bit_rate_that_its_encoder_takes()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-closest");
        harness.Encoder.HighestAudioBitrate = 192_000;
        await harness.SelectAsync(ExportPurpose.YouTube);
        Assert.That((harness.Audio.Bitrate.Value, harness.Panel.Summary.Value), Is.EqualTo((192_000, "MP4 · H.264 · about 8 Mbps · AAC 192 kbps · SDR")));

        // The line tells what comes out, whatever is typed.
        harness.Audio.Bitrate.Value = 256_000;
        Assert.That(harness.Panel.Summary.Value, Does.Contain("AAC 192 kbps"));
    }

    // An ending that is typed goes to FFmpeg, which has a codec of its own for some.
    [AvaloniaTest]
    [TestCase("movie.webm", null, null, "WEBM · VP9 · about 8 Mbps · Opus 192 kbps · SDR")]
    [TestCase("movie.mkv", null, null, "MKV · H.264 · about 8 Mbps · 192 kbps · SDR")]
    [TestCase("movie.mkv", "libx265", "flac", "MKV · HEVC · about 8 Mbps · FLAC 192 kbps · SDR")]
    [TestCase("movie.mov", "prores_ks", "pcm_s16le", "MOV · ProRes 422 · about 147 Mbps · PCM · SDR")]
    [TestCase("movie.wmv", null, null, "WMV · about 8 Mbps · 192 kbps · SDR")]
    public async Task The_line_names_the_codecs_that_the_file_gets(string file, string? video, string? audio, string line)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-line");
        harness.Panel.FileName.Value = file;
        if (video is not null) ((FFmpegVideoEncoderSettings)harness.Video).Codec.Value = new CodecRecord(video, video);
        if (audio is not null) ((FFmpegAudioEncoderSettings)harness.Audio).Codec.Value = new CodecRecord(audio, audio);

        Assert.That(harness.Panel.Summary.Value, Is.EqualTo(line));
    }

    [AvaloniaTest]
    public async Task A_vertical_video_crops_the_scene_or_shows_all_of_it()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-vertical");
        await harness.SelectAsync(ExportPurpose.Vertical);

        Assert.That((harness.Video.DestinationSize.Value, harness.Panel.Draft.Value.FrameFit.Value),
            Is.EqualTo((new PixelSize(1080, 1920), FrameFitMode.Crop)));
        await harness.ChooseAsync(ExportStrings.AspectRatio, "4:5");
        await harness.ChooseAsync(ExportStrings.SizeAdjustment, ExportStrings.ShowAll);
        Assert.That((harness.Video.DestinationSize.Value, harness.Panel.Draft.Value.FrameFit.Value),
            Is.EqualTo((new PixelSize(1080, 1350), FrameFitMode.BlurredBackground)));

        // The other purposes have the shape of the scene.
        await harness.SelectAsync(ExportPurpose.Mp4);
        Assert.That(harness.Panel.Draft.Value.FrameFit.Value, Is.EqualTo(FrameFitMode.Letterbox));
    }

    [AvaloniaTest]
    [TestCase(10, "20 MB")]
    [TestCase(120, "20 MB")]
    [TestCase(600, "50 MB")]
    public async Task Discord_gets_a_file_that_stays_within_the_limit(double seconds, string limit)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-discord", seconds: seconds);
        await harness.SelectAsync(ExportPurpose.Discord);
        await harness.ChooseAsync(ExportStrings.SizeLimit, limit);

        long bytes = harness.Panel.Draft.Value.SizeLimit!.Value;
        double expected = (harness.Video.Bitrate.Value + harness.Audio.Bitrate.Value) * seconds / 8;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes, Is.EqualTo(int.Parse(limit.Split(' ')[0]) * 1024L * 1024));
            // As much as fits, unless the picture has all it needs.
            Assert.That(expected, Is.LessThan(bytes).And.GreaterThan(Math.Min(bytes * 0.9, 20_000_000 * seconds / 8)));
            // Fewer pixels where they would be starved.
            Assert.That(harness.Video.DestinationSize.Value.Height, Is.EqualTo(seconds < 60 ? 1080 : seconds < 300 ? 720 : 480));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Discord_follows_the_length_of_the_scene(bool whileClosed)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-discord-length", seconds: 60);
        await harness.SelectAsync(ExportPurpose.Discord);
        await harness.ChooseAsync(ExportStrings.SizeLimit, "20 MB");
        long bytes = harness.Panel.Draft.Value.SizeLimit!.Value;

        await LengthenAsync(120);
        double expected = (harness.Video.Bitrate.Value + harness.Audio.Bitrate.Value) * 120d / 8;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected, Is.LessThan(bytes).And.GreaterThan(bytes * 0.9));
            Assert.That(harness.Video.DestinationSize.Value.Height, Is.EqualTo(720));
        }

        // A bit rate of the user's own stays.
        harness.Video.Bitrate.Value = 3_000_000;
        await harness.SettleAsync();
        await LengthenAsync(240);
        Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(3_000_000));

        async Task LengthenAsync(double seconds)
        {
            if (whileClosed) harness.Panel.Close();
            harness.Scene.Duration.Value = MediaTime.FromSeconds(seconds);
            if (whileClosed)
            {
                harness.Panel.Toggle();
                await harness.SettleAsync();
            }
            else
            {
                await WaitForSceneAsync(harness);
            }
        }
    }

    [AvaloniaTest]
    public async Task Sound_alone_goes_into_the_format_that_is_chosen()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-sound", sampleRate: 96000);
        await harness.SelectAsync(ExportPurpose.Audio);
        string name = Path.GetFileNameWithoutExtension(harness.Panel.FileName.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.FileName.Value, Is.EqualTo($"{name}.mp3"));
            Assert.That(harness.Panel.ShowsPicture.Value, Is.False);
            Assert.That((harness.Audio.Bitrate.Value, harness.Audio.SampleRate.Value), Is.EqualTo((192_000, 48000)));
        }

        await harness.ChooseAsync(ExportStrings.AudioQuality, ExportStrings.High);
        await harness.ChooseAsync(ExportStrings.Format, "AAC");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.FileName.Value, Is.EqualTo($"{name}.m4a"));
            Assert.That(harness.Panel.Draft.Value.DestinationFile.Value, Is.EqualTo(harness.PathOf($"{name}.m4a")));
            Assert.That(harness.Audio.Bitrate.Value, Is.EqualTo(320_000));
        }

        // Samples that go into the file as they are stay as the scene has them.
        ExportChoiceViewModel quality = harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.AudioQuality);
        Assert.That(quality.IsUsed.Value, Is.True);
        await harness.ChooseAsync(ExportStrings.Format, "WAV");
        Assert.That((Path.GetExtension(harness.Panel.FileName.Value), harness.Audio.SampleRate.Value, quality.IsUsed.Value), Is.EqualTo((".wav", 96000, false)));

        // Typing the ending chooses it too.
        harness.Panel.FileName.Value = "song.m4a";
        await harness.SettleAsync();
        Assert.That((Selected(harness, ExportStrings.Format), harness.Panel.FileName.Value, harness.Audio.SampleRate.Value, quality.IsUsed.Value),
            Is.EqualTo(("AAC", "song.m4a", 48000, true)));
    }

    [AvaloniaTest]
    public async Task A_gif_is_small_and_made_by_FFmpeg()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-gif");
        await harness.SelectAsync(ExportPurpose.Gif);
        await harness.ChooseAsync(ExportStrings.FrameSize, ExportStrings.Medium);
        await harness.ChooseAsync(ExportStrings.FrameRate, "10 fps");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetExtension(harness.Panel.FileName.Value), Is.EqualTo(".gif"));
            Assert.That(harness.Panel.Draft.Value.SelectedEncoder.Value, Is.InstanceOf<FFmpegControlledEncodingExtension>());
            Assert.That((harness.Video.DestinationSize.Value, harness.Video.FrameRate.Value), Is.EqualTo((new PixelSize(720, 405), new Rational(10))));
        }
    }

    [AvaloniaTest]
    public async Task A_file_for_editing_keeps_what_is_transparent_when_that_is_chosen()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-editing");
        await harness.SelectAsync(ExportPurpose.Editing);
        var video = (FFmpegVideoEncoderSettings)harness.Video;
        (int, string) opaque = (video.Format.Value, Profile());

        await harness.ChooseAsync(ExportStrings.Background, ExportStrings.Transparent);
        (int, string) transparent = (video.Format.Value, Profile());
        await harness.ChooseAsync(ExportStrings.Background, ExportStrings.Opaque);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetExtension(harness.Panel.FileName.Value), Is.EqualTo(".mov"));
            Assert.That(opaque, Is.EqualTo((FFPixelFormat.None, "2")));
            Assert.That(transparent, Is.EqualTo((FFPixelFormat.YUVA444P10LE, "4")));
            Assert.That((video.Format.Value, Profile()), Is.EqualTo(opaque));
        }

        string Profile() => video.Options.Value.Single(option => option.Name.Value == "profile").Value.Value;
    }

    [AvaloniaTest]
    public async Task A_name_of_the_users_own_stays_when_the_format_changes()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-name");
        string standard = harness.Panel.FileName.Value;
        await harness.SelectAsync(ExportPurpose.YouTube);
        string forYouTube = harness.Panel.FileName.Value;
        await harness.SelectAsync(ExportPurpose.X);
        string forX = harness.Panel.FileName.Value;

        harness.Panel.FileName.Value = "Trailer.mp4";
        await harness.SelectAsync(ExportPurpose.Audio);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(standard, Is.EqualTo("panel-name.mp4"));
            Assert.That(forYouTube, Is.EqualTo("panel-name YouTube.mp4"));
            Assert.That(forX, Is.EqualTo("panel-name X.mp4"));
            Assert.That(harness.Panel.FileName.Value, Is.EqualTo("Trailer.mp3"));
        }
    }

    [AvaloniaTest]
    public async Task A_name_that_the_panel_makes_is_never_that_of_media_in_the_scene()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-media");
        string before = harness.Panel.FileName.Value;
        harness.Panel.Close();
        await TestShell.AddElementAsync(harness.Editor, () =>
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(harness.PathOf(before)));
            return new Graphics.SourceVideo { Source = { Value = source } };
        }, MediaTime.Zero, MediaTime.FromSeconds(5));

        await harness.OpenPanelAsync();

        Assert.That((before, harness.Panel.FileName.Value), Is.EqualTo(("panel-media.mp4", "panel-media 2.mp4")));
    }

    // Letter by letter, and after everything was deleted. It gets the ending of the format, as in the dialogs of the systems.
    [AvaloniaTest]
    [TestCase("Harbo", "Harb", "Harbor 2.mp4", "Harbor 2.mp4")]
    [TestCase("", "m", "my film", "my film.mp4")]
    [TestCase("my.", "my.f", "my.film", "my.film.mp4")]
    public async Task The_settings_stay_while_a_name_is_typed(string first, string second, string typed, string file)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-typed");
        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.High);
        UseFFmpeg(harness);
        harness.Audio.SampleRate.Value = 44100;
        int bitrate = harness.Video.Bitrate.Value;

        foreach (string text in new[] { first, second, typed }) harness.Panel.FileName.Value = text;
        await harness.SettleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Panel.CanExport.Value, harness.Panel.Draft.Value.DestinationFile.Value), Is.EqualTo((true, harness.PathOf(file))));
            Assert.That(harness.Panel.Draft.Value.SelectedEncoder.Value, Is.InstanceOf<FFmpegControlledEncodingExtension>());
            Assert.That((harness.Video.Bitrate.Value, harness.Audio.SampleRate.Value), Is.EqualTo((bitrate, 44100)));
            Assert.That(Selected(harness, ExportStrings.Quality), Is.EqualTo(ExportStrings.High));
        }

        // The field shows the ending once the user has left it.
        Assert.That(harness.Panel.FileName.Value, Is.EqualTo(typed));
        harness.Panel.CompleteName();
        Assert.That(harness.Panel.FileName.Value, Is.EqualTo(file));
    }

    // FFmpeg takes other samples for AAC than for PCM.
    [AvaloniaTest]
    public async Task An_ending_for_sound_alone_brings_the_samples_of_its_format()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-typed-wav");
        UseFFmpeg(harness);
        FFmpegAudioEncoderSettings.AudioFormat before = ((FFmpegAudioEncoderSettings)harness.Audio).Format.Value;

        harness.Panel.FileName.Value = "song.wav";
        await harness.SettleAsync();

        Assert.That((before, ((FFmpegAudioEncoderSettings)harness.Audio).Format.Value, harness.Panel.Summary.Value),
            Is.EqualTo((FFmpegAudioEncoderSettings.AudioFormat.Fltp, FFmpegAudioEncoderSettings.AudioFormat.Default, "WAV · PCM")));
    }

    [AvaloniaTest]
    public async Task What_was_chosen_for_a_purpose_is_there_when_the_user_comes_back_to_it()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-options");
        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.Low);
        int low = harness.Video.Bitrate.Value;
        await harness.SelectAsync(ExportPurpose.X);
        string other = Selected(harness, ExportStrings.Quality);

        await harness.SelectAsync(ExportPurpose.Mp4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other, Is.EqualTo(ExportStrings.Standard));
            Assert.That(Selected(harness, ExportStrings.Quality), Is.EqualTo(ExportStrings.Low));
            Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(low));
        }
    }

    [AvaloniaTest]
    public async Task What_was_set_is_there_when_the_panel_opens_again()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-again");
        await harness.SelectAsync(ExportPurpose.X);
        string folder = Directory.CreateDirectory(harness.PathOf("other")).FullName;
        harness.Panel.SetFolder(folder);
        harness.Panel.ShowDetails();
        harness.Video.Bitrate.Value = 12_345_000;
        harness.Panel.Draft.Value.SupersampleFactor.Value = 2;

        harness.Panel.Close();
        await harness.OpenPanelAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Panel.Purpose.Value, harness.Panel.Folder.Value), Is.EqualTo((ExportPurpose.X, folder)));
            Assert.That((harness.Video.Bitrate.Value, harness.Panel.Draft.Value.SupersampleFactor.Value), Is.EqualTo((12_345_000, 2)));
        }
    }

    [AvaloniaTest]
    public async Task The_panel_of_another_scene_starts_with_the_purpose_and_the_folder_of_the_last_export()
    {
        string folder;
        using (ExportPanelHarness first = await ExportPanelHarness.OpenAsync("panel-first"))
        {
            folder = first.Folder;
            await first.AddSoundAsync("first.mp3");
        }

        (_, _, var editor) = await TestShell.OpenNewSceneAsync("panel-second");
        editor.ExportPanel.Toggle();

        Assert.That((editor.ExportPanel.Purpose.Value, editor.ExportPanel.Folder.Value), Is.EqualTo((ExportPurpose.Audio, folder)));
    }

    [AvaloniaTest]
    public async Task A_part_of_the_scene_stays_where_it_is_when_the_scene_changes()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-range", seconds: 10);
        harness.Scene.Start.Value = MediaTime.FromSeconds(2);
        await WaitForSceneAsync(harness);
        harness.Panel.RangeStart.Value = 0.2;
        harness.Panel.RangeEnd.Value = 0.6;
        TimeRange part = Seconds(4, 8);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(part));
            // The user counts from where the scene starts.
            Assert.That(harness.Panel.RangeText.Value, Is.EqualTo("0:02.0 – 0:06.0"));
            Assert.That(harness.Panel.LengthText.Value, Is.EqualTo("0:04"));
            Assert.That(harness.Panel.HasRange.Value, Is.True);
        }

        harness.Scene.Duration.Value = MediaTime.FromSeconds(20);
        await WaitForSceneAsync(harness);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(part));
            Assert.That((harness.Panel.RangeStart.Value, harness.Panel.RangeEnd.Value), Is.EqualTo((0.1, 0.3)).Using(Close));
        }

        // What the scene no longer has is not exported.
        harness.Scene.Duration.Value = MediaTime.FromSeconds(5);
        await WaitForSceneAsync(harness);
        Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(Seconds(4, 7)));

        harness.Panel.ResetRange();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.Draft.Value.Range.Value, Is.Null);
            Assert.That((harness.Panel.RangeStart.Value, harness.Panel.RangeEnd.Value, harness.Panel.HasRange.Value), Is.EqualTo((0d, 1d, false)));
        }
    }

    // There is always one between them, and it is one of the scene.
    [AvaloniaTest]
    public async Task The_ends_of_the_part_go_to_whole_frames()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-frames", seconds: 1, frameRate: 25);

        harness.Panel.RangeStart.Value = 0.41;
        harness.Panel.RangeEnd.Value = 0.415;
        Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(Frames(10, 11)));

        harness.Panel.RangeEnd.Value = 1;
        harness.Panel.RangeStart.Value = 0.998;
        Assert.That(harness.Panel.Draft.Value.Range.Value, Is.EqualTo(Frames(24, 25)));

        static TimeRange Frames(int start, int end) => TimeRange.FromRange(MediaTime.FromFrames(start, new Rational(25)), MediaTime.FromFrames(end, new Rational(25)));
    }

    [AvaloniaTest]
    public async Task The_details_show_every_setting_with_the_codec_first()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-details", frameRate: 24);
        UseFFmpeg(harness);
        harness.Panel.ShowDetails();
        ExportDetailsViewModel details = harness.Panel.Details.Value!;
        ExportListFieldViewModel rate = Field<ExportListFieldViewModel>(details.Video, ExportStrings.FrameRate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((details.HasVideo.Value, details.HasAudio.Value), Is.EqualTo((true, true)));
            Assert.That(details.Video[0], Is.InstanceOf<ExportEditorFieldViewModel>());
            Assert.That(details.Audio[0], Is.InstanceOf<ExportEditorFieldViewModel>());
            Assert.That(rate.Selected.Value, Is.EqualTo(new ExportFieldOption(ExportStrings.SameAsScene, "24 fps", new Rational(24))));
            // The page of the choices has the size.
            Assert.That(details.Video.Select(field => field.Name), Does.Not.Contain(ExportStrings.FrameSize));
        }

        rate.Selected.Value = rate.Options.Single(option => option.Text == "60 fps");
        ExportTextFieldViewModel bitrate = Field<ExportTextFieldViewModel>(details.Video, ExportStrings.Bitrate);
        bitrate.Text.Value = "24.5";
        string summary = harness.Panel.Summary.Value;
        bitrate.Text.Value = "fast";
        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Video.FrameRate.Value, harness.Video.Bitrate.Value), Is.EqualTo((new Rational(60), 24_500_000)));
            Assert.That(summary, Is.EqualTo("MP4 · H.264 · about 25 Mbps · AAC 192 kbps · SDR"));
            Assert.That(bitrate.Text.Value, Is.EqualTo("24.5"));
        }

        harness.Panel.ShowExport();
        Assert.That(harness.Panel.Details.Value, Is.Null);
    }

    // They are the user's own from then on, until the row that decides one of them is used again.
    [AvaloniaTest]
    public async Task What_was_set_in_the_details_stays_when_something_else_changes()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-own-settings");
        harness.Panel.ShowDetails();
        Field<ExportTextFieldViewModel>(harness.Panel.Details.Value!.Video, ExportStrings.Bitrate).Text.Value = "33";
        harness.Audio.SampleRate.Value = 44100;
        harness.Panel.ShowExport();

        harness.Panel.RangeEnd.Value = 0.5;
        await harness.ChooseAsync(ExportStrings.FrameSize, "4K");
        harness.Panel.FileName.Value = "another name.mp4";
        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Video.DestinationSize.Value, harness.Video.Bitrate.Value, harness.Audio.SampleRate.Value),
                Is.EqualTo((new PixelSize(3840, 2160), 33_000_000, 44100)));
            Assert.That(harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.Quality).Options.Any(option => option.IsSelected.Value), Is.False);
            Assert.That(Selected(harness, ExportStrings.FrameSize), Is.EqualTo("4K"));
        }

        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.Standard);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Video.Bitrate.Value, harness.Audio.SampleRate.Value), Is.EqualTo((27_858_000, 44100)));
            Assert.That(Selected(harness, ExportStrings.Quality), Is.EqualTo(ExportStrings.Standard));
        }
    }

    // The bit rate goes with the frames that the video really has.
    [AvaloniaTest]
    public async Task The_quality_follows_a_frame_rate_of_the_users_own()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-own-rate");
        int before = harness.Video.Bitrate.Value;

        harness.Video.FrameRate.Value = new Rational(60);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(before * Math.Pow(2, 0.6)).Within(1000));
            Assert.That(harness.Video.FrameRate.Value, Is.EqualTo(new Rational(60)));
            Assert.That(Selected(harness, ExportStrings.Quality), Is.EqualTo(ExportStrings.Standard));
        }
    }

    [AvaloniaTest]
    public async Task Another_encoder_takes_over_what_was_chosen()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-encoder");
        await harness.ChooseAsync(ExportStrings.FrameSize, "720p");
        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.High);
        int bitrate = harness.Video.Bitrate.Value;

        UseFFmpeg(harness);

        var video = (FFmpegVideoEncoderSettings)harness.Video;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((video.DestinationSize.Value, video.Bitrate.Value), Is.EqualTo((new PixelSize(1280, 720), bitrate)));
            // With crf, x264 would take no notice of the bit rate.
            Assert.That(video.Options.Value.Select(option => option.Name.Value), Does.Not.Contain("crf"));
        }

        // Options that the user edits in the list are theirs too.
        video.Options.Value.Single(option => option.Name.Value == "preset").Value.Value = "slow";
        video.Options.Value.Add(new AdditionalOption("crf", "17"));
        await harness.ChooseAsync(ExportStrings.FrameSize, "1080p");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(video.Options.Value.Select(option => option.Value.Value), Is.EqualTo(new[] { "slow", "high", "17" }));
            Assert.That(harness.Panel.Summary.Value, Does.Contain("CRF"));
            Assert.That(harness.Panel.Choices.Where(choice => !choice.IsUsed.Value).Select(choice => choice.Name), Is.EqualTo(new[] { ExportStrings.Quality, ExportStrings.Chapters }), "the scene has no markers");
        }
    }

    [AvaloniaTest]
    public async Task The_picture_has_the_shape_that_the_scene_has_now()
    {
        TestGpu.RequireAnyDevice();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-picture", width: 160, height: 90);
        await WaitForPictureAsync(new PixelSize(160, 90));

        harness.Scene.FrameSize.Value = new PixelSize(90, 160);
        await WaitForPictureAsync(new PixelSize(90, 160));

        // The encoder adds bars for another shape, which the picture shows too.
        CustomField(harness, ExportStrings.FrameSize).Text.Value = "100 × 100";
        await WaitForPictureAsync(new PixelSize(100, 100));

        // While its end is dragged it shows that, and what the export starts with otherwise.
        Avalonia.Media.IImage? start = harness.Panel.Thumbnail.Image.Value;
        harness.Panel.IsEndDragged.Value = true;
        Avalonia.Media.IImage? end = await WaitForAnotherAsync(start);
        harness.Panel.IsEndDragged.Value = false;
        await WaitForAnotherAsync(end);

        async Task<Avalonia.Media.IImage?> WaitForAnotherAsync(Avalonia.Media.IImage? before)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.Thumbnail.Image.Value != before, TestLimits.Hang, "The picture stayed.");
            return harness.Panel.Thumbnail.Image.Value;
        }

        Task WaitForPictureAsync(PixelSize size) => HeadlessTestHelpers.WaitUntilAsync(
            () => harness.Panel.Thumbnail.Image.Value is { } image && (image.Size.Width, image.Size.Height) == (size.Width, size.Height),
            TestLimits.Hang, $"There is no picture of {size}.");
    }

    // What was set in the details is not theirs to change.
    [AvaloniaTest]
    public async Task The_settings_follow_a_scene_that_gets_another_size_and_rate()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-scene");
        await harness.ChooseAsync(ExportStrings.Quality, ExportStrings.High);
        harness.Audio.SampleRate.Value = 44100;

        harness.Scene.FrameSize.Value = new PixelSize(1080, 1920);
        harness.Scene.FrameRate.Value = new Rational(60);
        await WaitForSceneAsync(harness);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Video.DestinationSize.Value, harness.Video.FrameRate.Value), Is.EqualTo((new PixelSize(1080, 1920), new Rational(60))));
            Assert.That(Selected(harness, ExportStrings.Quality), Is.EqualTo(ExportStrings.High));
        }

        // Also while the panel is closed.
        harness.Panel.Close();
        harness.Scene.FrameSize.Value = new PixelSize(900, 900);
        await harness.OpenPanelAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((harness.Video.DestinationSize.Value, harness.Audio.SampleRate.Value), Is.EqualTo((new PixelSize(900, 900), 44100)));
            Assert.That(Selected(harness, ExportStrings.FrameSize), Is.EqualTo(ExportStrings.Custom));
        }
    }

    // A number of channels that is none of the usual layouts stays, and more of them get more of the bit rate, once.
    [AvaloniaTest]
    public async Task The_channels_are_picked_by_their_layout_and_the_bit_rate_goes_with_them()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-layouts");
        harness.Panel.ShowDetails();
        ExportListFieldViewModel channels = Field<ExportListFieldViewModel>(harness.Panel.Details.Value!.Audio, ExportStrings.AudioChannels);
        string[] layouts = [.. channels.Options.Select(option => option.Text)];

        channels.Selected.Value = channels.Options.Single(option => option.Text == "5.1 surround");
        (int, int) surround = (harness.Audio.Channels.Value, harness.Audio.Bitrate.Value);
        channels.Selected.Value = channels.Options.Single(option => option.Text == ExportStrings.Mono);
        (int, int) mono = (harness.Audio.Channels.Value, harness.Audio.Bitrate.Value);
        harness.Audio.Channels.Value = 7;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layouts, Is.EqualTo(new[] { ExportStrings.Mono, ExportStrings.Stereo, "5.1 surround", "7.1 surround" }));
            Assert.That((surround, mono), Is.EqualTo(((6, 576_000), (1, 96_000))));
            Assert.That(channels.Options.Select(option => option.Value), Is.EqualTo(new object[] { 1, 2, 6, 7, 8 }));
            Assert.That(channels.Selected.Value?.Text, Is.EqualTo("7 ch"));
        }
    }

    // HDR brings the codec and the depth that it needs, and the details say so.
    [AvaloniaTest]
    public async Task The_color_is_one_setting()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-color");
        UseFFmpeg(harness);
        harness.Panel.ShowDetails();
        ExportListFieldViewModel color = Field<ExportListFieldViewModel>(harness.Panel.Details.Value!.Video, ExportStrings.Color);
        string? before = color.Selected.Value?.Text;

        color.Selected.Value = color.Options.Single(option => option.Text == "HDR10 (PQ)");

        var video = (FFmpegVideoEncoderSettings)harness.Video;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo("SDR"));
            Assert.That((video.ColorTrc.Value, video.ColorPrimaries.Value), Is.EqualTo((FFColorTransfer.SMPTE2084, FFColorPrimaries.BT2020)));
            Assert.That(harness.Panel.Summary.Value, Does.EndWith("HDR10 (PQ)"));
        }

        // The profile of H.264 would keep HEVC from starting.
        harness.Panel.RangeEnd.Value = 0.5;
        Assert.That(video.Options.Value.Single(option => option.Name.Value == "profile").Value.Value, Is.EqualTo("main10"));

        video.ColorTrc.Value = FFColorTransfer.GAMMA28;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(color.Selected.Value?.Text, Is.EqualTo(ExportStrings.Custom));
            Assert.That(harness.Panel.Summary.Value, Does.EndWith(ExportStrings.CustomColor));
        }
    }

    // The settings that a codec takes no notice of are not on the page.
    [AvaloniaTest]
    public async Task A_setting_that_the_encoder_ignores_is_left_out()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-ignored");
        await harness.SelectAsync(ExportPurpose.Gif);
        harness.Panel.ShowDetails();
        ExportDetailsViewModel details = harness.Panel.Details.Value!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(details.HasAudio.Value, Is.False);
            Assert.That(Field<ExportTextFieldViewModel>(details.Video, ExportStrings.Bitrate).IsUsed.Value, Is.False);
            Assert.That(Field<ExportListFieldViewModel>(details.Video, ExportStrings.FrameRate).IsUsed.Value, Is.True);
            Assert.That(details.Video.Select(field => field.Name), Has.None.EqualTo(ExportStrings.Color));
        }

        // Each frame of ProRes stands alone.
        await harness.SelectAsync(ExportPurpose.Editing);
        details = harness.Panel.Details.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Field<ExportTextFieldViewModel>(details.Video, ExportStrings.KeyframeInterval).IsUsed.Value, Is.False);
            Assert.That(Field<ExportListFieldViewModel>(details.Video, ExportStrings.Color).IsUsed.Value, Is.True);
        }
    }

    // The encoder of Windows can leave the picture or the sound out of the file.
    [AvaloniaTest]
    public async Task A_sound_that_is_turned_off_can_be_turned_on_again()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-silent");
        harness.Panel.Draft.Value.SelectedEncoder.Value = new SilentEncoder();
        var sound = (SilentEncoder.Sound)harness.Audio;
        sound.Codec.Value = SilentEncoder.SoundCodec.None;

        harness.Panel.ShowDetails();
        ExportDetailsViewModel details = harness.Panel.Details.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((details.HasVideo.Value, details.HasAudio.Value), Is.EqualTo((true, true)));
            Assert.That(details.Audio.Where(field => field.IsUsed.Value), Is.EqualTo(new[] { details.Audio[0] }), "The codec is left.");
        }

        sound.Codec.Value = SilentEncoder.SoundCodec.Auto;
        // The limit of the peaks is for a sound that gets another loudness.
        Assert.That(details.Audio.Where(field => field.Name != ExportStrings.PeakLimit).Select(field => field.IsUsed.Value), Has.All.True);
    }

    [AvaloniaTest]
    public async Task A_preset_is_saved_from_the_details_and_used_again()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-preset");
        var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
        OutputPresetItem[] before = [.. presets.Items];
        try
        {
            harness.Panel.ShowDetails();
            Field<ExportTextFieldViewModel>(harness.Panel.Details.Value!.Video, ExportStrings.Bitrate).Text.Value = "33";
            harness.Audio.SampleRate.Value = 44100;
            harness.Panel.SavePreset(" Archive ");
            await harness.SettleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presets.Items.Except(before).Select(item => item.Name.Value), Is.EqualTo(new[] { "Archive" }));
                Assert.That(harness.Panel.Presets.Selected.Value?.Text, Is.EqualTo("Archive"));
                Assert.That(harness.Panel.Purposes.Any(purpose => purpose.IsSelected.Value), Is.False);
                // It would bring a file name of this scene to another one.
                Assert.That(presets.Items.Except(before).Single().Json.ContainsKey("DestinationFile"), Is.False);
            }

            await harness.SelectAsync(ExportPurpose.X);
            Assert.That((harness.Panel.Presets.Selected.Value?.Text, harness.Video.Bitrate.Value), Is.Not.EqualTo(("Archive", 33_000_000)));
            Choose(harness, "Archive");
            await harness.SettleAsync();
            Assert.That((harness.Video.Bitrate.Value, harness.Audio.SampleRate.Value), Is.EqualTo((33_000_000, 44100)));

            // Under the same name it takes the place of the one before.
            harness.Panel.ShowDetails();
            Field<ExportTextFieldViewModel>(harness.Panel.Details.Value!.Video, ExportStrings.Bitrate).Text.Value = "21";
            harness.Panel.SavePreset("Archive");
            Choose(harness, ExportStrings.NoPreset);
            Choose(harness, "Archive");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presets.Items.Except(before).Count(), Is.EqualTo(1));
                Assert.That(harness.Video.Bitrate.Value, Is.EqualTo(21_000_000));
            }

            harness.Panel.DeletePreset();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(presets.Items, Is.EquivalentTo(before));
                Assert.That(harness.Panel.Purpose.Value, Is.EqualTo(ExportPurpose.Mp4));
            }
        }
        finally
        {
            foreach (OutputPresetItem item in presets.Items.Except(before).ToArray()) presets.Items.Remove(item);
            presets.SaveItems();
        }
    }

    // The scene of another project can have another size and rate, which the preset leaves to it.
    [AvaloniaTest]
    public async Task A_preset_goes_by_the_scene_but_for_what_was_set()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-preset-scene");
        var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
        OutputPresetItem[] before = [.. presets.Items];
        try
        {
            // An earlier version had a preset of this name, which is not offered.
            harness.Panel.SavePreset("HLG");
            harness.Scene.FrameSize.Value = new PixelSize(1280, 720);
            await WaitForSceneAsync(harness);
            Choose(harness, ExportStrings.NoPreset);
            Choose(harness, "HLG");

            Assert.That((harness.Video.DestinationSize.Value, harness.Audio.SampleRate.Value, harness.Audio.Channels.Value), Is.EqualTo((new PixelSize(1280, 720), 48000, 2)));

            harness.Audio.Channels.Value = 1;
            harness.Audio.Bitrate.Value = 64_000;
            harness.Panel.SavePreset("Voice");
            Choose(harness, ExportStrings.NoPreset);
            Choose(harness, "Voice");
            Assert.That((harness.Audio.Channels.Value, harness.Audio.Bitrate.Value), Is.EqualTo((1, 64_000)));
        }
        finally
        {
            foreach (OutputPresetItem item in presets.Items.Except(before).ToArray()) presets.Items.Remove(item);
            presets.SaveItems();
        }
    }

    // PCM takes any rate, also once a preset has it.
    [AvaloniaTest]
    public async Task A_preset_for_editing_keeps_the_sample_rate_of_the_scene()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-preset-pcm", sampleRate: 96000);
        await harness.SelectAsync(ExportPurpose.Editing);
        int before = harness.Audio.SampleRate.Value;
        try
        {
            harness.Panel.SavePreset("Master");
            Assert.That((before, harness.Panel.Purpose.Value, harness.Audio.SampleRate.Value), Is.EqualTo((96000, ExportPurpose.Preset, 96000)));
        }
        finally
        {
            harness.Panel.DeletePreset();
        }
    }

    // One of an earlier version tells the format by the file that it was saved from.
    [AvaloniaTest]
    [TestCase("/movies/Voice.MP3", "panel-former-audio.mp3")]
    [TestCase(null, "panel-former-audio.mp4")]
    public async Task A_preset_of_an_earlier_version_keeps_its_format(string? file, string name)
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-former-audio");
        var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
        var former = new OutputPresetItem(Services.PrimitiveImpls.SceneOutputExtension.Instance, new JsonObject { ["DestinationFile"] = file }, "Voice");
        presets.Items.Add(former);
        try
        {
            Choose(harness, "Voice");
            Assert.That((harness.Panel.FileName.Value, harness.Panel.ShowsPicture.Value), Is.EqualTo((name, file is null)));
        }
        finally
        {
            presets.Items.Remove(former);
        }
    }

    // Another window and the sync of the settings change them while the panel is open.
    [AvaloniaTest]
    public async Task The_presets_follow_what_becomes_of_them_elsewhere()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-presets-elsewhere");
        var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
        harness.Panel.SavePreset("Mine");
        OutputPresetItem mine = presets.Items.Single(item => item.Name.Value == "Mine");
        var synced = new OutputPresetItem(Services.PrimitiveImpls.SceneOutputExtension.Instance, (JsonObject)mine.Json.DeepClone(), "Synced");
        try
        {
            presets.Items.Add(synced);
            Assert.That(harness.Panel.Presets.Options.Select(option => option.Text), Is.SupersetOf(new[] { "Mine", "Synced" }));

            presets.Items.Remove(mine);
            Assert.That((harness.Panel.Purpose.Value, harness.Panel.Presets.Selected.Value?.Text), Is.EqualTo((ExportPurpose.Mp4, ExportStrings.NoPreset)));
            Assert.That(harness.Panel.Presets.Options.Select(option => option.Text), Does.Contain("Synced").And.Not.Contain("Mine"));
        }
        finally
        {
            presets.Items.Remove(mine);
            presets.Items.Remove(synced);
            presets.SaveItems();
        }
    }

    // Earlier versions made presets of their own, which the purposes stand for now. They stay in the file.
    [AvaloniaTest]
    public async Task The_presets_of_an_earlier_version_are_not_offered()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("panel-former-presets");
        var presets = (IOutputPresetStore)harness.Editor.GetService(typeof(IOutputPresetStore))!;
        var former = new OutputPresetItem(Services.PrimitiveImpls.SceneOutputExtension.Instance, [], "YouTube 1080p 60fps", "Platform.YouTube_1080p60");
        presets.Items.Add(former);
        try
        {
            harness.Panel.Close();
            await harness.OpenPanelAsync();

            Assert.That(harness.Panel.Presets.Options.Select(option => option.Text), Does.Not.Contain("YouTube 1080p 60fps"));
        }
        finally
        {
            presets.Items.Remove(former);
        }
    }

    private sealed class SilentEncoder : ControllableEncodingExtension
    {
        public enum SoundCodec
        {
            Auto,
            None,
        }

        public override IEnumerable<string> SupportExtensions() => [".mp4"];

        public override EncodingController CreateController(string file) => new Controller(file);

        public sealed class Sound : AudioEncoderSettings
        {
            public Sound() => ScanProperties<Sound>();

            public IProperty<SoundCodec> Codec { get; } = Property.CreateValue(SoundCodec.Auto);

            public override bool IsUsed(IProperty property) => ReferenceEquals(property, Codec) || Codec.Value != SoundCodec.None;
        }

        private sealed class Controller(string file) : EncodingController(file)
        {
            public override bool IsAudioEnabled => AudioSettings.Codec.Value != SoundCodec.None;

            public override VideoEncoderSettings VideoSettings { get; } = new();

            public override Sound AudioSettings { get; } = new();

            public override ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token) => ValueTask.CompletedTask;
        }
    }

    private static readonly IEqualityComparer<(double, double)> Close = EqualityComparer<(double, double)>.Create(
        (a, b) => Math.Abs(a.Item1 - b.Item1) < 0.001 && Math.Abs(a.Item2 - b.Item2) < 0.001);

    private static string Selected(ExportPanelHarness harness, string row)
        => harness.Panel.Choices.Single(choice => choice.Name == row).Options.Single(option => option.IsSelected.Value).Text;

    private static void UseFFmpeg(ExportPanelHarness harness)
        => harness.Panel.Draft.Value.SelectedEncoder.Value = harness.Panel.Draft.Value.Encoders.OfType<FFmpegControlledEncodingExtension>().Single();

    private static ExportTextFieldViewModel CustomField(ExportPanelHarness harness, string row)
        => (ExportTextFieldViewModel)harness.Panel.Choices.Single(choice => choice.Name == row).Custom!;

    private static T Field<T>(IEnumerable<ExportFieldViewModel> fields, string name) where T : ExportFieldViewModel
        => fields.OfType<T>().Single(field => field.Name == name);

    private static void Choose(ExportPanelHarness harness, string preset)
        => harness.Panel.Presets.Selected.Value = harness.Panel.Presets.Options.Single(option => option.Text == preset);

    private static TimeRange Seconds(double start, double end) => TimeRange.FromRange(MediaTime.FromSeconds(start), MediaTime.FromSeconds(end));

    // The panel follows the scene a moment after an edit.
    private static async Task WaitForSceneAsync(ExportPanelHarness harness)
    {
        int version = harness.Panel.SceneVersion.Value;
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.SceneVersion.Value > version, TestLimits.Hang);
        await harness.SettleAsync();
    }
}
