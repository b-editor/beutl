using System.Runtime.CompilerServices;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Graphics;

// On the GPU a text color other than black and white goes through a runtime shader, and each one left a copy of its
// uniforms to the finalizer (#5450).
[TestFixture]
[NonParallelizable]
public sealed class TextColorShaderFinalizationTests
{
    private const int Count = 120;

    [Test]
    public void Colored_text_on_the_GPU_leaves_no_uniform_data_to_the_finalizer()
    {
        VulkanTestEnvironment.EnsureAvailable();
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        VulkanTestEnvironment.InvokeOnRenderThread(() => RenderColoredText(Count));
        long drawn = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            Assert.That(
                left,
                Is.GreaterThanOrEqualTo(Count * 9 / 10),
                "The counter missed the copies SkiaSharp leaves."
            );
            Assert.That(drawn, Is.LessThan(Count / 10));
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderColoredText(int count)
    {
        var scene = new Scene(640, 64 * ((count + 9) / 10), "colored-text");
        for (int i = 0; i < count; i++)
        {
            var text = new TextBlock
            {
                Text = { Value = "I" },
                Size = { Value = 24 },
                Fill = { Value = new SolidColorBrush(Color.FromArgb(255, (byte)(20 + i), 90, 160)) },
            };
            text.AlignmentX.Value = AlignmentX.Left;
            text.AlignmentY.Value = AlignmentY.Top;
            text.Transform.Value = new TranslateTransform(i % 10 * 64, i / 10 * 64);
            var element = new Element { ZIndex = { Value = i }, Length = { Value = MediaTime.FromSeconds(1) } };
            element.Objects.Add(text);
            scene.Children.Add(element);
        }

        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Delivery)
        {
            CacheOptions = RenderCacheOptions.Disabled,
        };
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
    }
}
