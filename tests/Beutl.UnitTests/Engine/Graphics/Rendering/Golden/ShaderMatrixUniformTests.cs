using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

// SkSL reads matrix uniform data column-major. A canonical SKMatrix value that kept Skia's row-major storage
// order would reach the shader transposed, which for an affine matrix silently drops the translation column.
[NonParallelizable]
[TestFixture]
public class ShaderMatrixUniformTests
{
    private const int Width = 200;
    private const int Height = 200;

    private const int SquareSize = 96;

    // Chosen so the shifted rect stays fully inside the frame and no probe lands on an antialiased edge.
    private const int TranslationX = 60;

    [Test]
    public void SkMatrixUniform_TranslatesSampledCoordinatesByItsTranslationColumn()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var identity = new SampleOffsetNode(SKMatrix.CreateIdentity());
            using var translated = new SampleOffsetNode(SKMatrix.CreateTranslation(TranslationX, 0));

            using Bitmap unshifted = Render(identity);
            using Bitmap shifted = Render(translated);

            float[] unshiftedSamples = ReadSamples(unshifted);
            float[] shiftedSamples = ReadSamples(shifted);
            (int dx, int dy, double error) = BestIntegerShift(unshiftedSamples, shiftedSamples, 96);
            TestContext.WriteLine(
                $"identity coverage={ImageMetrics.CountCoveredPixels(unshifted)} "
                    + $"shifted coverage={ImageMetrics.CountCoveredPixels(shifted)} "
                    + $"best shift=({dx},{dy}) error={error:F6} "
                    + $"error@0={ShiftedMeanAbsoluteError(unshiftedSamples, shiftedSamples, 0, 0):F6}"
            );

            Assert.Multiple(() =>
            {
                Assert.That(ImageMetrics.FirstNonFinite(("unshifted", unshifted), ("shifted", shifted)), Is.Null);

                // Non-vacuity: an empty source would match at every candidate shift.
                Assert.That(
                    ImageMetrics.CountCoveredPixels(unshifted),
                    Is.GreaterThan(Width * Height / 8),
                    "the identity-matrix render must contain substantial opaque coverage."
                );

                // A dropped translation column leaves the best match at (0, 0).
                Assert.That(dx, Is.EqualTo(-TranslationX));
                Assert.That(dy, Is.Zero);

                // An integer translation resolves to exact texel fetches; measured 0.000000 on Vulkan.
                Assert.That(error, Is.LessThan(0.005));
            });
        });
    }

    [Test]
    public void SkMatrixUniform_MatchesAnExplicitColumnMajorFloatSequence()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var matrix = SKMatrix.CreateScaleTranslation(0.5f, 2f, TranslationX, 24);
            using var viaMatrix = new SampleOffsetNode(matrix);
            using var viaFloats = new SampleOffsetNode([
                matrix.ScaleX,
                matrix.SkewY,
                matrix.Persp0,
                matrix.SkewX,
                matrix.ScaleY,
                matrix.Persp1,
                matrix.TransX,
                matrix.TransY,
                matrix.Persp2,
            ]);

            using Bitmap fromMatrix = Render(viaMatrix);
            using Bitmap fromFloats = Render(viaFloats);

            GoldenImageHarness.AssertByteIdentical(fromFloats, fromMatrix);
        });
    }

    private static Bitmap Render(RenderNode node)
    {
        using RenderTarget target = RenderTarget.Create(Width, Height)
            ?? throw new InvalidOperationException("Could not allocate the matrix-uniform target.");
        using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 1, 1, new Size(Width, Height)))
        {
            canvas.Clear();
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, Width, Height),
                    OutputScale = 1,
                    MaxWorkingScale = 1,
                    CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                }
            );
            renderer.Render(canvas);
        }

        return target.Snapshot();
    }

    // The search reads every row thousands of times, and Bitmap.GetRow asks Skia for the pixels at each call.
    private static float[] ReadSamples(Bitmap bitmap)
    {
        var samples = new float[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<Half> row = bitmap.GetRow<Half>(y);
            for (int x = 0; x < Width * 4; x++)
                samples[(y * Width * 4) + x] = (float)row[x];
        }

        return samples;
    }

    /// <summary>
    /// Returns the integer shift within <paramref name="radius"/> that best aligns <paramref name="shifted"/>
    /// onto <paramref name="reference"/>, together with the mean absolute error at that shift.
    /// </summary>
    private static (int Dx, int Dy, double Error) BestIntegerShift(float[] reference, float[] shifted, int radius)
    {
        int bestDx = 0;
        int bestDy = 0;
        double bestError = double.PositiveInfinity;

        // The small shifts first: once a good one is found, the others soon turn out to be worse.
        foreach (int dy in Enumerable.Range(-radius, (2 * radius) + 1).OrderBy(Math.Abs))
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                double error = ShiftedMeanAbsoluteError(reference, shifted, dx, dy, bestError);
                if (error < bestError)
                {
                    bestError = error;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        return (bestDx, bestDy, bestError);
    }

    // Every output pixel contributes, with out-of-frame reference samples read as transparent. Averaging over
    // the overlap instead would make a large shift with a near-empty overlap the cheapest match.
    // An error above limit comes back as infinity, without the rest of the picture.
    private static double ShiftedMeanAbsoluteError(
        float[] reference,
        float[] shifted,
        int dx,
        int dy,
        double limit = double.PositiveInfinity
    )
    {
        const double Samples = (double)Width * Height * 4;
        double sum = 0;
        for (int row = 0; row < Height; row++)
        {
            if (sum > limit * Samples)
                return double.PositiveInfinity;

            // From the middle of the drawn square, where a wrong shift shows at once.
            int y = (row + (SquareSize / 2)) % Height;
            int sourceY = y - dy;
            bool rowInRange = sourceY >= 0 && sourceY < Height;
            int referenceRow = sourceY * Width * 4;
            int shiftedRow = y * Width * 4;
            for (int x = 0; x < Width; x++)
            {
                int sourceX = x - dx;
                bool inRange = rowInRange && sourceX >= 0 && sourceX < Width;
                for (int channel = 0; channel < 4; channel++)
                {
                    float a = inRange ? reference[referenceRow + (sourceX * 4) + channel] : 0f;
                    float b = shifted[shiftedRow + (x * 4) + channel];
                    sum += Math.Abs(a - b);
                }
            }
        }

        return sum / Samples;
    }

    // Samples the upstream source through a float3x3 uniform. The bounds contract keeps the full frame so a
    // translated sample stays inside the stage output instead of being cropped away.
    private sealed class SampleOffsetNode : RenderNode
    {
        private const string Source = """
            uniform shader src;
            uniform float3x3 xform;

            half4 main(float2 coord) {
                float3 mapped = xform * float3(coord, 1.0);
                return src.eval(mapped.xy);
            }
            """;

        private static readonly RenderBoundsContract s_bounds = RenderBoundsContract.CreateFullInput(static input =>
            input.Inflate(96)
        );

        private readonly RectGeometry _geometry;
        private readonly Geometry.Resource _geometryResource;
        private readonly Brush.Resource _fillResource;
        private readonly GeometryRenderNode _source;
        private readonly ShaderDescription _description;

        public SampleOffsetNode(SKMatrix matrix)
            : this(bindings => bindings.Uniform("xform", matrix)) { }

        public SampleOffsetNode(float[] columnMajor)
            : this(bindings => bindings.Uniform("xform", columnMajor)) { }

        private SampleOffsetNode(Action<ShaderBindingBuilder> bindings)
        {
            _geometry = new RectGeometry { Width = { Value = SquareSize }, Height = { Value = SquareSize } };
            _geometryResource = _geometry.ToResource(CompositionContext.Default);
            _fillResource = new SolidColorBrush(new Color(255, 220, 120, 40)).ToResource(CompositionContext.Default);
            _source = new GeometryRenderNode(_geometryResource, _fillResource, null);
            _description = ShaderDescription.WholeSource(Source, s_bounds, bindings);
        }

        public override void Process(RenderNodeContext context)
        {
            RenderFragmentHandle source = context.RecordNode(_source, [])[0];
            context.Publish(context.Shader(source, _description));
        }

        protected override void OnDispose(bool disposing)
        {
            _source.Dispose();
            _fillResource.Dispose();
            _geometryResource.Dispose();
            base.OnDispose(disposing);
        }
    }
}
