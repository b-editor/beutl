using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[NonParallelizable]
[TestFixture]
public class ExportSnapshotGpuDownscaleTests
{
    [TestCase(1f, false)]
    [TestCase(2f, false)]
    [TestCase(3f, false)]
    [TestCase(1f, true)]
    [TestCase(2f, true)]
    [TestCase(3f, true)]
    public async Task SnapshotExportFrameAsync_MatchesCpuReferenceFormatAndPixels(float renderScale, bool sdrBgra)
    {
        VulkanTestEnvironment.EnsureAvailable();
        BitmapColorSpace? sdrSpace = sdrBgra ? BitmapColorSpace.Srgb : null;

        var shape = new EllipseShape();
        shape.Width.Value = 40;
        shape.Height.Value = 40;
        shape.AlignmentX.Value = AlignmentX.Center;
        shape.AlignmentY.Value = AlignmentY.Center;
        shape.Fill.Value = new SolidColorBrush(Color.FromArgb(255, 220, 120, 60));

        (Renderer renderer, Bitmap cpuReference, Task<Bitmap> gpuExportTask) =
            VulkanTestEnvironment.InvokeOnRenderThread(() =>
            {
                var r = new Renderer(64, 64, RenderIntent.Delivery, renderScale: renderScale);
                using Drawable.Resource resource = shape.ToResource(CompositionContext.Default);
                r.Render(new CompositionFrame([resource], default, new PixelSize(64, 64), null));

                using Bitmap raw = r.Snapshot();
                Bitmap downscaled = SupersampleDownscaler.ToFrameSize(raw, r.FrameSize, r.OutputScale);
                Bitmap reference;
                if (sdrSpace is not null)
                {
                    reference = downscaled.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, sdrSpace);
                    if (!ReferenceEquals(downscaled, raw))
                        downscaled.Dispose();
                }
                else
                {
                    reference = ReferenceEquals(downscaled, raw) ? raw.Clone() : downscaled;
                }

                Task<Bitmap> exportTask = r.SnapshotExportFrameAsync(sdrSpace);
                return (r, reference, exportTask);
            });

        using (renderer)
        using (cpuReference)
        using (Bitmap gpuExport = await gpuExportTask)
        {
            Assert.Multiple(() =>
            {
                Assert.That(gpuExport.Width, Is.EqualTo(64));
                Assert.That(gpuExport.Height, Is.EqualTo(64));
                Assert.That(
                    gpuExport.ColorType,
                    Is.EqualTo(sdrBgra ? BitmapColorType.Bgra8888 : BitmapColorType.RgbaF16)
                );
                Assert.That(gpuExport.AlphaType, Is.EqualTo(BitmapAlphaType.Premul));
                Assert.That(
                    gpuExport.ColorSpace,
                    Is.EqualTo(sdrBgra ? BitmapColorSpace.Srgb : BitmapColorSpace.LinearSrgb)
                );
            });

            // Center pixel must match the ellipse's color closely between GPU and CPU downscale/conversion paths.
            if (sdrBgra)
            {
                var actual = gpuExport.SKBitmap.GetPixel(32, 32);
                var expected = cpuReference.SKBitmap.GetPixel(32, 32);
                Assert.Multiple(() =>
                {
                    Assert.That(actual.Red, Is.EqualTo(expected.Red).Within(3));
                    Assert.That(actual.Green, Is.EqualTo(expected.Green).Within(3));
                    Assert.That(actual.Blue, Is.EqualTo(expected.Blue).Within(3));
                    Assert.That(actual.Alpha, Is.EqualTo(expected.Alpha).Within(3));
                });
            }
            else
            {
                ReadOnlySpan<ushort> actualRow = gpuExport.GetRow<ushort>(32);
                ReadOnlySpan<ushort> expectedRow = cpuReference.GetRow<ushort>(32);
                for (int c = 0; c < 4; c++)
                {
                    float a = (float)BitConverter.UInt16BitsToHalf(actualRow[32 * 4 + c]);
                    float e = (float)BitConverter.UInt16BitsToHalf(expectedRow[32 * 4 + c]);
                    Assert.That(a, Is.EqualTo(e).Within(0.02f));
                }
            }
        }
    }
}
