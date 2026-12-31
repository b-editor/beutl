using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tests.Rendering;

public sealed class ExportOrchestrationTests
{
    [Test]
    public void Encoder_registration_resolves_builtin_ffmpeg_and_rejects_unknown_extension()
    {
        var registration = new EncoderRegistration(new ServiceCollection().BuildServiceProvider());

        Assert.Multiple(() =>
        {
            Assert.That(registration.FindAllForOutput("movie.mp4"), Is.Not.Empty);
            Assert.That(registration.FindAllForOutput("movie.unknown"), Is.Empty);
        });
    }

    [TestCase(SpeakerLayout.Mono)]
    [TestCase(SpeakerLayout.Stereo)]
    [TestCase(SpeakerLayout.Surround51)]
    [TestCase(SpeakerLayout.Surround71)]
    public void Export_composer_uses_the_scene_layout_and_forces_original_source_for_audio(SpeakerLayout layout)
    {
        var scene = new Scene(64, 64, "export")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            ChannelLayout = { Value = layout },
        };

        using SceneComposer composer = ExportRendererFactory.CreateComposer(scene, TestFonts.Manager, new DecoderRegistry(new()), 44100);

        Assert.Multiple(() =>
        {
            Assert.That(composer.Compositor.ForceOriginalSource, Is.True);
            Assert.That(composer.Compositor.DisableResourceShare, Is.True);
            Assert.That(composer.SampleRate, Is.EqualTo(44100));
            Assert.That(composer.ChannelLayout, Is.EqualTo(scene.GetChannelLayout()));
        });
    }

    [Test]
    public async Task Export_uses_and_reports_the_scene_channel_count()
    {
        var encoder = new DelegateEncoder(".layout-test", async (controller, frames, samples, token) =>
        {
            Assert.That(controller.AudioSettings.Channels.Value, Is.EqualTo(6));
            Assert.That(controller.AudioSettings.Bitrate.Value, Is.EqualTo(384_000));
            Assert.That(samples.ChannelLayout, Is.EqualTo(AudioChannelLayout.Surround51));
            using var audio = await samples.ReadNextSamples(32);
            Assert.That(audio!.ChannelCount, Is.EqualTo(6));
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token);
        });
        var scene = new Scene(64, 64, "layout")
        {
            Duration = { Value = MediaTime.FromSeconds(0.1) },
            ChannelLayout = { Value = SpeakerLayout.Surround51 },
        };
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));
        var response = await exporter.ExportAsync(scene, Path.Combine(TestWorkspace.CreateDirectory(), "movie.layout-test"),
            new Rational(30), 48000, 1, CancellationToken.None, TestFonts.Manager);
        Assert.That(response.AudioChannels, Is.EqualTo(scene.GetChannelLayout().ChannelCount));
    }

    [Test]
    public async Task Missing_encoder_surfaces_codec_unavailable()
    {
        var exporter = new VideoExporter(new EncoderRegistration(new ServiceCollection().BuildServiceProvider()), new DecoderRegistry(new()));
        var scene = new Scene(64, 64, "export") { Duration = { Value = MediaTime.FromSeconds(1) } };

        await Assert.ThrowsAsync<CodecUnavailableException>(async () =>
            await exporter.ExportAsync(
                scene,
                Path.Combine(TestWorkspace.CreateDirectory(), "movie.unknown"),
                new Rational(30, 1),
                44100,
                1,
                CancellationToken.None,
                TestFonts.Manager));
    }

    [Test]
    public async Task Missing_ffmpeg_libraries_surface_codec_unavailable_without_starting_worker()
    {
        var exporter = new VideoExporter(new EncoderRegistration(new ServiceCollection().BuildServiceProvider()), new DecoderRegistry(new()));
        var scene = new Scene(64, 64, "export") { Duration = { Value = MediaTime.FromSeconds(1) } };
        FFmpegLibraryState.MarkMissing();

        try
        {
            // .mkv is FFmpeg-only (AVFoundation does not support it), so there is no fallback
            // encoder and the missing-libraries failure surfaces as CodecUnavailable on every OS.
            await Assert.ThrowsAsync<CodecUnavailableException>(async () =>
                await exporter.ExportAsync(
                    scene,
                    Path.Combine(TestWorkspace.CreateDirectory(), "movie.mkv"),
                    new Rational(30, 1),
                    44100,
                    1,
                    CancellationToken.None,
                    TestFonts.Manager));
        }
        finally
        {
            FFmpegLibraryState.MarkInstalled();
        }
    }

    [Test]
    public async Task Frame_progress_reaches_total_only_after_encode_returns()
    {
        var progress = new List<(long Completed, long Total)>();
        bool completedWasReportedBeforeReturn = false;
        var encoder = new DelegateEncoder(".progress-test", async (controller, frames, _, token) =>
        {
            for (long frame = 0; frame < frames.FrameCount; frame++)
            {
                token.ThrowIfCancellationRequested();
                using Bitmap? bitmap = await frames.ReadNextFrame();
                completedWasReportedBeforeReturn |= progress.Any(item => item.Total > 0 && item.Completed == item.Total);
            }
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token);
        });
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));
        var scene = new Scene(64, 64, "progress") { Duration = { Value = MediaTime.FromSeconds(0.1) } };

        ExportVideoResponse response = await exporter.ExportAsync(
            scene,
            Path.Combine(TestWorkspace.CreateDirectory(), "movie.progress-test"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager,
            onProgress: (completed, total) => progress.Add((completed, total)));

        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Is.EqualTo(3));
            Assert.That(completedWasReportedBeforeReturn, Is.False);
            Assert.That(progress.Select(item => item.Completed), Is.EqualTo(new long[] { 0, 1, 2, 3 }));
            Assert.That(progress, Has.All.Matches<(long Completed, long Total)>(item => item.Total == 3));
            Assert.That(progress[^1], Is.EqualTo((3L, 3L)));
        });
    }

    [Test]
    public async Task Audio_only_output_gets_no_frames_and_ignores_missing_video_sources()
    {
        string directory = TestWorkspace.CreateDirectory();
        long framesSeen = -1;
        long samplesSeen = -1;
        var encoder = new DelegateEncoder(".audio-only", async (controller, frames, samples, token) =>
        {
            framesSeen = frames.FrameCount;
            samplesSeen = samples.SampleCount;
            using Bitmap? frame = await frames.ReadNextFrame();
            Assert.That(frame, Is.Null);
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token);
        }, videoEnabled: false);
        var scene = new Scene(64, 64, "audio-only") { Duration = { Value = MediaTime.FromSeconds(0.1) } };
        _ = new Project { Items = { scene } };
        scene.Children.Add(CreateMissingVideoElement(directory));
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));

        ExportVideoResponse response = await exporter.ExportAsync(
            scene,
            Path.Combine(directory, "sound.audio-only"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(framesSeen, Is.Zero);
            Assert.That(samplesSeen, Is.EqualTo(4410));
            Assert.That(response.Frames, Is.Zero);
            Assert.That(response.Samples, Is.EqualTo(4410));
        });
    }

    [Test]
    public async Task Audio_only_progress_follows_the_samples_and_reaches_total_only_after_publishing()
    {
        string output = Path.Combine(TestWorkspace.CreateDirectory(), "sound.audio-progress");
        var progress = new List<(long Completed, long Total, bool Published)>();
        var encoder = new DelegateEncoder(".audio-progress", async (controller, _, samples, token) =>
        {
            for (int block = 0; block < 4; block++)
            {
                using AudioBuffer? audio = await samples.ReadNextSamples(4410);
            }
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token);
        }, videoEnabled: false);
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));
        var scene = new Scene(64, 64, "audio-progress") { Duration = { Value = MediaTime.FromSeconds(0.4) } };

        await exporter.ExportAsync(scene, output, new Rational(30, 1), 44100, 1, CancellationToken.None, TestFonts.Manager,
            onProgress: (completed, total) => progress.Add((completed, total, File.Exists(output))));

        Assert.That(progress, Is.EqualTo(new[]
        {
            (100L, 400L, false), (200L, 400L, false), (300L, 400L, false), (399L, 400L, false), (400L, 400L, true)
        }));
    }

    [Test]
    public async Task Output_with_video_still_rejects_missing_video_sources()
    {
        string directory = TestWorkspace.CreateDirectory();
        var encoder = new DelegateEncoder(".with-video", (_, _, _, _) => Task.CompletedTask);
        var scene = new Scene(64, 64, "with-video") { Duration = { Value = MediaTime.FromSeconds(0.1) } };
        _ = new Project { Items = { scene } };
        scene.Children.Add(CreateMissingVideoElement(directory));
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));

        await Assert.ThrowsAsync<RenderingUnavailableException>(async () =>
            await exporter.ExportAsync(
                scene,
                Path.Combine(directory, "movie.with-video"),
                new Rational(30, 1),
                44100,
                1,
                CancellationToken.None,
                TestFonts.Manager));
    }

    [Test]
    public async Task Output_with_an_unopenable_source_names_it()
    {
        string directory = TestWorkspace.CreateDirectory();
        string bad = Path.Combine(directory, "sound.wav");
        File.WriteAllText(bad, "not a sound");
        var encoder = new DelegateEncoder(".unopenable", (_, _, _, _) => Task.CompletedTask, videoEnabled: false);
        var scene = new Scene(64, 64, "unopenable") { Duration = { Value = MediaTime.FromSeconds(0.1) } };
        _ = new Project { Items = { scene } };
        var source = new SoundSource();
        source.ReadFrom(new Uri(bad));
        var sound = new SourceSound { Source = { Value = source } };
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(directory, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(sound);
        scene.Children.Add(element);
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));

        RenderingUnavailableException? failure = await Assert.ThrowsAsync<RenderingUnavailableException>(async () =>
            await exporter.ExportAsync(
                scene,
                Path.Combine(directory, "movie.unopenable"),
                new Rational(30, 1),
                44100,
                1,
                CancellationToken.None,
                TestFonts.Manager));

        Assert.That(failure!.Message, Does.Contain(bad));
    }

    // A scene that starts between two frames is exported from the frame the preview begins at (#6258), so the sound, its
    // progress and the reported length begin there too.
    [Test]
    public async Task Audio_of_a_scene_that_starts_between_frames_begins_at_its_first_frame()
    {
        string output = Path.Combine(TestWorkspace.CreateDirectory(), "sound.audio-start");
        var progress = new List<long>();
        var encoder = new DelegateEncoder(".audio-start", async (controller, _, _, token) =>
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token), videoEnabled: false);
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));
        var scene = CreateSceneFromBetweenFrames("audio-start", endFrame: 12);

        ExportVideoResponse response = await exporter.ExportAsync(scene, output, new Rational(30, 1), 48000, 1,
            CancellationToken.None, TestFonts.Manager, onProgress: (_, total) => progress.Add(total));

        Assert.Multiple(() =>
        {
            // Frames 1 to 11, which are 11 frames of 1600 samples.
            Assert.That(response.Samples, Is.EqualTo(17600));
            Assert.That(response.Duration, Is.EqualTo("00:00:00.3666667"));
            Assert.That(progress, Is.EqualTo(new long[] { 366 }));
        });
    }

    [Test]
    public async Task A_source_before_the_first_exported_frame_is_not_demanded()
    {
        string directory = TestWorkspace.CreateDirectory();
        long framesSeen = -1;
        var encoder = new DelegateEncoder(".before-start", async (controller, frames, _, token) =>
        {
            framesSeen = frames.FrameCount;
            await File.WriteAllTextAsync(controller.OutputFile, "encoded output", token);
        });
        var scene = CreateSceneFromBetweenFrames("before-start", endFrame: 3);
        _ = new Project { Items = { scene } };
        Element element = CreateMissingVideoElement(directory);
        element.Length.Value = MediaTime.FromFrames(1, new Rational(30));
        scene.Children.Add(element);
        var exporter = new VideoExporter(new EncoderRegistration(encoder), new DecoderRegistry(new()));

        await exporter.ExportAsync(scene, Path.Combine(directory, "movie.before-start"), new Rational(30, 1), 44100, 1,
            CancellationToken.None, TestFonts.Manager);

        Assert.That(framesSeen, Is.EqualTo(2));
    }

    // Starts 0.7 frames after frame 0 at 30 fps, so that it is exported from frame 1.
    private static Scene CreateSceneFromBetweenFrames(string name, int endFrame)
    {
        var rate = new Rational(30);
        var start = new MediaTime(MediaTime.FromFrames(1, rate).Flicks * 7 / 10);
        return new Scene(64, 64, name)
        {
            Start = { Value = start },
            Duration = { Value = MediaTime.FromFrames(endFrame, rate) - start },
        };
    }

    private static Element CreateMissingVideoElement(string directory)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(Path.Combine(directory, "missing.mov")));
        var drawable = new SourceVideo();
        drawable.Source.Value = source;
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(directory, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(drawable);
        return element;
    }

    [Test]
    public void Shared_container_falls_back_to_avfoundation_after_ffmpeg_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("AVFoundation is only registered on macOS.");
        }

        IReadOnlyList<ControllableEncodingExtension> candidates =
            new EncoderRegistration(new ServiceCollection().BuildServiceProvider()).FindAllForOutput("movie.mp4");

        Assert.Multiple(() =>
        {
            Assert.That(candidates, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(candidates[0], Is.InstanceOf<FFmpegHeadlessEncodingExtension>());
            Assert.That(
                candidates.Any(encoder => encoder is Beutl.Extensions.AVFoundation.Encoding.AVFEncodingExtension),
                Is.True);
        });
    }

    [Test]
    public void Missing_worker_falls_through_to_avfoundation_instead_of_codec_unavailable()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("AVFoundation is only registered on macOS.");
        }

        if (FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
        {
            Assert.Ignore("An FFmpeg worker is present next to the test host; the fallback path is not exercised.");
        }

        var exporter = new VideoExporter(new EncoderRegistration(new ServiceCollection().BuildServiceProvider()), new DecoderRegistry(new()));
        var scene = new Scene(64, 64, "export") { Duration = { Value = MediaTime.FromSeconds(1) } };
        string output = Path.Combine(TestWorkspace.CreateDirectory(), "movie.mov");

        // Only the export call may ignore environment failures: assertions run outside the try so
        // a wrong Encoder/Warnings value fails instead of being converted into Assert.Ignore.
        ExportVideoResponse? response = null;
        try
        {
            response = exporter.ExportAsync(
                    scene,
                    output,
                    new Rational(30, 1),
                    44100,
                    1,
                    CancellationToken.None,
                    TestFonts.Manager,
                    crf: 28)
                .AsTask()
                .GetAwaiter()
                .GetResult();
        }
        catch (CodecUnavailableException)
        {
            Assert.Fail("The FFmpeg worker being absent must fall through to AVFoundation, not surface codec_unavailable.");
        }
        catch (Exception ex)
        {
            // The FFmpeg skip is what matters here; AVFoundation itself may not run in a headless runner.
            Assert.Ignore($"AVFoundation encode could not run in this environment: {ex.GetType().Name}.");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(output), Is.True);
            Assert.That(response!.Encoder, Is.EqualTo("AVFoundation"));
            Assert.That(
                response.Warnings,
                Has.Some.Contains("AVFoundation").And.Some.Contains("crf").And.Some.Contains("ignored"));
        });
    }
}
