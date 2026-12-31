using System.Reactive.Subjects;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[NonParallelizable]
public sealed class ExportFrameCountTests
{
    private static readonly int[] s_projectRates = [24, 25, 30, 50, 60];

    // Dragging the scene end snaps it with RoundToFrame
    [Test]
    public void Counts_every_frame_of_a_snapped_scene_length([ValueSource(nameof(s_projectRates))] int rate)
    {
        var mismatches = new List<string>();
        for (int frames = 1; frames <= 3000; frames++)
        {
            MediaTime duration = MediaTime.FromSeconds((frames + 0.25) / rate)
                .RoundToFrame(new Rational(rate), MidpointRounding.AwayFromZero);
            long count = FrameProviderImpl.ToFrameCount(duration, new Rational(rate));
            if (count != frames)
                mismatches.Add($"{frames} frames ({duration.Flicks} flicks) counted as {count}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    // "Set end time to the current frame" ends the scene one frame after a snapped frame,
    // which is what TimelineTabViewModel.SetSceneEndAfterFrame and SceneTimeRangeService.SetEnd do
    [Test]
    public void Counts_every_frame_when_the_end_is_set_after_a_frame(
        [ValueSource(nameof(s_projectRates))] int rate,
        [Values(0, 37)] int startFrame)
    {
        var frameRate = new Rational(rate);
        MediaTime start = MediaTime.FromSeconds((double)startFrame / rate).RoundToFrame(frameRate, MidpointRounding.AwayFromZero);
        var mismatches = new List<string>();
        for (int frames = 1; frames <= 3000; frames++)
        {
            MediaTime lastFrame = MediaTime.FromSeconds((double)(startFrame + frames - 1) / rate)
                .RoundToFrame(frameRate, MidpointRounding.AwayFromZero);
            MediaTime end = lastFrame + MediaTime.FromFrames(1, frameRate);
            MediaTime duration = end - start;
            long count = FrameProviderImpl.ToFrameCount(duration, frameRate);
            if (count != frames)
                mismatches.Add($"{frames} frames ({duration.Flicks} flicks) counted as {count}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    // FrameProviderImpl places frame n at MediaTime.FromFrames(n, rate)
    [TestCase(30000, 1001)]
    [TestCase(24000, 1001)]
    [TestCase(60000, 1001)]
    public void Counts_every_frame_at_a_fractional_rate(long numerator, long denominator)
    {
        var rate = new Rational(numerator, denominator);
        var mismatches = new List<string>();
        for (long frames = 1; frames <= 3000; frames++)
        {
            MediaTime duration = MediaTime.FromFrames(frames, rate);
            long count = FrameProviderImpl.ToFrameCount(duration, rate);
            if (count != frames)
                mismatches.Add($"{frames} frames ({duration.Flicks} flicks) counted as {count}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    // A length that went through ticks, the nearest one or as a file writes and reads it, can be just off the frame
    [TestCase(24000, 1001)]
    [TestCase(24, 1)]
    [TestCase(25, 1)]
    [TestCase(30000, 1001)]
    [TestCase(30, 1)]
    [TestCase(50, 1)]
    [TestCase(60000, 1001)]
    [TestCase(60, 1)]
    public void Counts_every_frame_of_a_length_that_went_through_ticks(long numerator, long denominator)
    {
        var rate = new Rational(numerator, denominator);
        var mismatches = new List<string>();
        for (long frames = 1; frames <= 3000; frames++)
        {
            MediaTime exact = MediaTime.FromFrames(frames, rate);
            MediaTime nearest = MediaTime.FromTimeSpan(exact.ToTimeSpan());
            MediaTime saved = MediaTime.FromTicks(
                exact.ToTicks(MidpointRounding.ToNegativeInfinity), MidpointRounding.ToPositiveInfinity);
            foreach (MediaTime duration in (MediaTime[])[nearest, saved])
            {
                long count = FrameProviderImpl.ToFrameCount(duration, rate);
                if (count != frames)
                    mismatches.Add($"{frames} frames ({duration.Flicks} flicks) counted as {count}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    [Test]
    public void Counts_no_frames_for_an_empty_duration_or_an_unusable_rate()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.Zero, new Rational(30)), Is.Zero);
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.FromSeconds(-1), new Rational(30)), Is.Zero);
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.FromSeconds(1), new Rational(0, 1)), Is.Zero);
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.FromSeconds(1), new Rational(1, 0)), Is.Zero);
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.FromSeconds(1), new Rational(0, 0)), Is.Zero);
            Assert.That(FrameProviderImpl.ToFrameCount(MediaTime.FromSeconds(1), new Rational(-30, -1)), Is.EqualTo(30));
        });
    }

    [Test]
    public async Task Providers_include_the_last_frame_and_sample_of_a_snapped_scene()
    {
        VulkanTestEnvironment.EnsureAvailable();
        const int rate = 30;
        const int frames = 10;
        const int sampleRate = 48000;
        // Ten frames at 30 fps, as a file stores them: rounded down to 3,333,333 ticks and read back just short
        // of a third of a second
        MediaTime exact = MediaTime.FromFrames(frames, new Rational(rate));
        var scene = new Scene(32, 32, "FrameCount")
        {
            Duration = { Value = MediaTime.FromTicks(exact.ToTicks(MidpointRounding.ToNegativeInfinity), MidpointRounding.ToPositiveInfinity) },
        };
        Assert.That(scene.Duration.Value, Is.LessThan(exact));

        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
        using var frameProgress = new Subject<MediaTime>();
        using var frameProvider = new FrameProviderImpl(scene, new Rational(rate), renderer, frameProgress);
        Assert.That(frameProvider.FrameCount, Is.EqualTo(frames));
        for (long frame = 0; frame < frameProvider.FrameCount; frame++)
        {
            using Bitmap? bitmap = await frameProvider.ReadNextFrame();
            Assert.That(bitmap?.Width, Is.EqualTo(32));
        }

        Assert.That(await frameProvider.ReadNextFrame(), Is.Null);

        using var composer = new SceneComposer(scene, TestFonts.RenderServices, disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = sampleRate,
        };
        using var sampleProgress = new Subject<MediaTime>();
        using var sampleProvider = new SampleProviderImpl(scene, composer, sampleRate, sampleProgress);
        Assert.That(sampleProvider.SampleCount, Is.EqualTo(sampleRate * frames / rate));
    }

    // #6775: the inner copy was late by the start of the part.
    [Test]
    public async Task A_part_of_a_scene_that_shows_itself_has_the_frames_of_the_whole_export()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var rate = new Rational(30);
        var scene = new Scene(32, 32, "Itself") { Duration = { Value = MediaTime.FromSeconds(4) } };
        scene.Children.Add(new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromFrames(1, rate) },
            Objects = { new RectShape { Width = { Value = 32 }, Height = { Value = 32 }, Fill = { Value = new SolidColorBrush(Colors.White) } } },
        });
        var inner = new SceneDrawable();
        inner.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, scene);
        scene.Children.Add(new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 1 },
            Objects = { inner },
        });

        int[] all = await FindWhiteFramesAsync();
        scene.ExportedPart = new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3));
        int[] part = await FindWhiteFramesAsync();

        Assert.That((all, part), Is.EqualTo((new[] { 30, 90 }, new[] { 0, 60 })));

        async Task<int[]> FindWhiteFramesAsync()
        {
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            using var progress = new Subject<MediaTime>();
            using var frames = new FrameProviderImpl(scene, rate, renderer, progress);
            var white = new List<int>();
            for (int i = 0; await frames.ReadNextFrame() is { } frame; i++)
            {
                using (frame)
                {
                    // Red comes first.
                    if (frame.GetPixelSpan<Half>()[0] > (Half)0.5) white.Add(i);
                }
            }

            return [.. white];
        }
    }

    // Encoders plan the export from the count they read at its start.
    [Test]
    public async Task Frame_provider_keeps_its_count_when_the_scene_length_changes()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var scene = new Scene(32, 32, "FixedCount") { Duration = { Value = MediaTime.FromSeconds(0.1) } };
        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
        using var frameProgress = new Subject<MediaTime>();
        using var frameProvider = new FrameProviderImpl(scene, new Rational(30), renderer, frameProgress);
        scene.Duration.Value = MediaTime.FromSeconds(1);

        int frames = 0;
        while (await frameProvider.ReadNextFrame() is { } bitmap)
        {
            bitmap.Dispose();
            frames++;
        }

        Assert.That((frameProvider.FrameCount, frames), Is.EqualTo((3L, 3)));
    }

    // At 59 fps a frame is not a whole number of flicks. From the rounded start, frame 15, to the end at frame 29.5, the
    // length measures just under 14.5 frames, while the preview plays the 15 frames from 15 to 29 (#6258). At 118 fps the
    // same length is 29 frames.
    [TestCase(59, 15)]
    [TestCase(118, 29)]
    public async Task Frame_provider_keeps_the_last_preview_frame_where_a_frame_is_not_whole_flicks(
        int exportRate, int frames)
    {
        VulkanTestEnvironment.EnsureAvailable();
        var sceneRate = new Rational(59);
        var start = new MediaTime(175_802_034);
        var scene = new Scene(32, 32, "BrokenFlicks")
        {
            FrameRate = { Value = sceneRate },
            Start = { Value = start },
            Duration = { Value = new MediaTime(352_800_000) - start },
        };
        Assert.That(PlaybackRange.From(start, start, scene.Duration.Value, sceneRate), Is.EqualTo(new PlaybackRange(15, 30)));

        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
        using var progress = new Subject<MediaTime>();
        using var provider = new FrameProviderImpl(scene, new Rational(exportRate), renderer, progress);

        int read = 0;
        while (await provider.ReadNextFrame() is { } bitmap)
        {
            bitmap.Dispose();
            read++;
        }

        Assert.That((provider.FrameCount, read), Is.EqualTo(((long)frames, frames)));
    }

    // Encoders read fixed-size blocks; the last one is zero-filled, and the count stays the one read at the start.
    [Test]
    public async Task Sample_provider_reads_blocks_in_order_then_ends()
    {
        const int sampleRate = 8000;
        var scene = new Scene(32, 32, "Samples") { Duration = { Value = MediaTime.FromSeconds(1.5) } };
        using var composer = new SceneComposer(scene, TestFonts.RenderServices, disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = sampleRate,
        };
        using var progress = new Subject<MediaTime>();
        using var provider = new SampleProviderImpl(scene, composer, sampleRate, progress);
        scene.Duration.Value = MediaTime.FromSeconds(3);

        long read = 0;
        while (await provider.ReadNextSamples(1024) is { } audio)
        {
            using (audio)
                Assert.That(audio.SampleCount, Is.EqualTo(1024));
            read += 1024;
        }

        Assert.That((provider.SampleCount, read), Is.EqualTo((12000L, 12288L)));
    }
}
