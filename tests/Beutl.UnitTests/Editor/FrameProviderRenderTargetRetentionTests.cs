using System.Reactive.Subjects;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Editor;

[NonParallelizable]
public sealed class FrameProviderRenderTargetRetentionTests
{
    [Test]
    public void Checkpoint_ReleasesEveryThirtyRenderedFrames()
    {
        var checkpoint = new RetainedRenderTargetCheckpoint();
        var releases = new List<int>();

        for (int frame = 1; frame <= 75; frame++)
        {
            if (checkpoint.Advance())
                releases.Add(frame);
        }

        Assert.That(releases, Is.EqualTo(new[] { 30, 60 }));
    }

    [Test]
    public async Task SequentialExportFrames_PeriodicallyReleaseRetainedIntermediateTargets()
    {
        VulkanTestEnvironment.EnsureAvailable();
        RetentionRun disabled = await RunSequentialExport(int.MaxValue);
        RetentionRun enabled = await RunSequentialExport(RetainedRenderTargetCheckpoint.DefaultReleaseInterval);

        Assert.Multiple(() =>
        {
            Assert.That(disabled.FrameCount, Is.EqualTo(150));
            Assert.That(enabled.FrameCount, Is.EqualTo(disabled.FrameCount));
            Assert.That(disabled.PeakRetainedBytes, Is.GreaterThan(0));
            Assert.That(disabled.FinalRetainedBytes, Is.GreaterThan(0));
            Assert.That(
                enabled.PeakRetainedBytes,
                Is.LessThan(disabled.PeakRetainedBytes / 2),
                "Periodic export checkpoints must materially reduce peak retention under the same workload."
            );
            Assert.That(
                enabled.FinalRetainedBytes,
                Is.Zero,
                "The final periodic export checkpoint must release every idle intermediate target."
            );
        });
    }

    [Test]
    public void ReleaseRetainedRenderTargets_DoesNotChangeCurrentFramePixels()
    {
        VulkanTestEnvironment.EnsureAvailable();
        RenderThread.Dispatcher.Invoke(() =>
        {
            Scene scene = CreateAnimatedBufferedEffectScene(frameRate: 30, frameCount: 150);
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            renderer.CacheOptions = RenderCacheOptions.Disabled;
            const int renderedFrameCount = 150;
            for (int frame = 0; frame < renderedFrameCount; frame++)
            {
                renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(frame / 30d)));
                if ((frame + 1) % RetainedRenderTargetCheckpoint.DefaultReleaseInterval != 0)
                    continue;

                using Bitmap before = renderer.Snapshot();
                long released = renderer.ReleaseRetainedRenderTargets();
                using Bitmap after = renderer.Snapshot();

                Assert.Multiple(() =>
                {
                    Assert.That(released, Is.GreaterThan(0));
                    Assert.That(renderer.RetainedRenderTargetBytes, Is.Zero);
                    Assert.That(after.GetPixelSpan().SequenceEqual(before.GetPixelSpan()), Is.True, $"Frame {frame}");
                });
            }
        });
    }

    private static async Task<RetentionRun> RunSequentialExport(int releaseInterval)
    {
        const int frameRate = 30;
        const int frameCount = 150;
        Scene scene = CreateAnimatedBufferedEffectScene(frameRate, frameCount);
        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
        renderer.CacheOptions = RenderCacheOptions.Disabled;
        using var progress = new Subject<MediaTime>();
        using var provider = new FrameProviderImpl(
            scene,
            new Rational(frameRate, 1),
            renderer,
            progress,
            releaseInterval
        );
        long peakRetainedBytes = 0;

        for (long frame = 0; frame < provider.FrameCount; frame++)
        {
            using Bitmap bitmap = (await provider.ReadNextFrame())!;
            Assert.That(bitmap.GetPixelSpan().ToArray(), Has.Some.Not.Zero);
            peakRetainedBytes = Math.Max(
                peakRetainedBytes,
                RenderThread.Dispatcher.Invoke(() => renderer.RetainedRenderTargetBytes)
            );
        }

        long retainedBytes = RenderThread.Dispatcher.Invoke(() => renderer.RetainedRenderTargetBytes);
        return new RetentionRun(provider.FrameCount, peakRetainedBytes, retainedBytes);
    }

    private static Scene CreateAnimatedBufferedEffectScene(int frameRate, int frameCount)
    {
        MediaTime duration = MediaTime.FromSeconds((double)frameCount / frameRate);
        var width = new KeyFrameAnimation<float>();
        width.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 24 },
                Easing = { Value = new LinearEasing() },
            }
        );
        width.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = duration },
                Value = { Value = 174 },
                Easing = { Value = new LinearEasing() },
            }
        );

        var shape = new RectShape
        {
            Height = { Value = 32 },
            Fill = { Value = Brushes.White },
            FilterEffect =
            {
                // A built-in Skia filter fuses onto the destination as a save layer and owns no
                // buffer, so the retention this measures needs an effect that opens its own target.
                Value = new InnerShadow { Sigma = { Value = new Size(4, 4) }, Color = { Value = Colors.Black } },
            },
        };
        shape.Width.SetKeyFrameAnimation(width);
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = duration },
            IsEnabled = { Value = true },
        };
        element.AddObject(shape);
        string root = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "frame-provider-retention-" + Guid.NewGuid().ToString("N")
        );
        var scene = new Scene(240, 120, "Retention")
        {
            Duration = { Value = duration },
            Uri = new Uri(Path.Combine(root, "retention.scene")),
        };
        element.Uri = new Uri(Path.Combine(root, "retention.belm"));
        scene.Children.Add(element);
        return scene;
    }

    private readonly record struct RetentionRun(long FrameCount, long PeakRetainedBytes, long FinalRetainedBytes);
}
