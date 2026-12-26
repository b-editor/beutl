using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Failure;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// Integration tests: concrete At(d) sources through real recorded nodes, asserting
// w = min(max(s_out, supply), maxWorkingScale) at the resulting materialization boundary.
[NonParallelizable]
[TestFixture]
public class SourceEffectiveScaleFlowTests
{
    private static float s_effectItemCustomWorkingScale;

    private static FilterEffectRenderNode MosaicNode()
    {
        var mosaic = new MosaicEffect();
        mosaic.TileSize.Value = new Size(10, 10);
        return new FilterEffectRenderNode(mosaic.ToResource(CompositionContext.Default));
    }

    [TestCase(0.5f, 1.0f, 1.0f)]
    [TestCase(1.0f, 1.0f, 1.0f)]
    [TestCase(2.0f, 1.0f, 2.0f)]
    [TestCase(2.0f, 0.5f, 2.0f, TestName = "HighDensitySource_NotClampedByReducedOutputScale")]
    [TestCase(0.5f, 2.0f, 2.0f)]
    [TestCase(1.0f, 2.0f, 2.0f)]
    [TestCase(2.0f, 2.0f, 2.0f)]
    [TestCase(2.0f, 4.0f, 4.0f)]
    [TestCase(2.0f, 1.5f, 2.0f)]
    public void ConcreteAtSource_ResolvesWorkingScaleToSupplyOrOutputFloor(
        float density,
        float outputScale,
        float expectedW
    )
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            MosaicNode(),
            EffectiveScale.At(density),
            outputScale
        );

        Assert.That(measurement.HasFragments, Is.True, "the effect dropped the input fragment");
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(expectedW).Within(1e-4),
            $"At({density}) @ outputScale {outputScale} resolved the wrong working scale"
        );
        Assert.That(
            measurement.EffectiveScale.IsUnbounded,
            Is.False,
            "a concrete source density was lost (treated as re-rasterizable vector)"
        );
    }

    [TestCase(float.PositiveInfinity, 4.0f)]
    [TestCase(2.0f, 2.0f)]
    public void MaxWorkingScale_CapsThroughTheNode(float maxWorkingScale, float expectedW)
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            MosaicNode(),
            EffectiveScale.At(4),
            outputScale: 1,
            maxWorkingScale
        );

        Assert.That(measurement.HasFragments, Is.True);
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(expectedW).Within(1e-4),
            $"maxWorkingScale {maxWorkingScale} did not cap the working scale through the node"
        );
    }

    [TestCase(0.25f, 1f, false, true)]
    [TestCase(0.25f, 0.5f, false, true)]
    [TestCase(0.5f, 1f, false, false)]
    [TestCase(1f, 0.5f, false, false)]
    [TestCase(0.625f, 0.55f, false, true)]
    [TestCase(0.25f, 1f, true, false)]
    public void PreviewFrame_ReportsWorkingScaleClampForVisibleMosaic(
        float imageScale,
        float outputScale,
        bool outsideViewport,
        bool expectClamp
    )
    {
        var source = new ImageSource();
        source.ReadFrom(TestMediaHelper.CreateTestImageUri(64, 48));
        using var image = source.ToResource(CompositionContext.Default);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            new ImageSourceRenderNode(image, Brushes.Resource.White, null),
            new TransformRenderNode(
                Matrix.CreateScale(imageScale, imageScale) * Matrix.CreateTranslation(outsideViewport ? 100 : 0, 0),
                TransformOperator.Prepend
            ),
            MosaicNode()
        );

        float ceiling = WorkingScaleCeiling.Preview(outputScale);
        var viewport = new Rect(0, 0, 64, 48);
        var request = new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            Purpose = RenderRequestPurpose.Frame,
            OutputScale = outputScale,
            MaxWorkingScale = ceiling,
            TargetDomain = viewport,
            RequestedRegion = viewport,
            CacheOptions = RenderCacheOptions.Disabled,
        };
        using var renderer = new RenderNodeRenderer(pipeline, request);
        using var target = new CpuRenderTarget(PixelRect.FromRect(viewport, outputScale).Size);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, outputScale, ceiling);

        float previewDensity = renderer.Measure().EffectiveScale.Value;
        float exportDensity = renderer
            .Measure(
                request with
                {
                    Intent = RenderIntent.Delivery,
                    OutputScale = 1,
                    MaxWorkingScale = WorkingScaleCeiling.Export(),
                }
            )
            .EffectiveScale.Value;
        PreviewRenderDiagnostics diagnostics = renderer.RenderWithDiagnostics(canvas, request, default);
        Assert.Multiple(() =>
        {
            Assert.That(exportDensity, Is.EqualTo(1 / imageScale));
            Assert.That(previewDensity, Is.EqualTo(Math.Min(ceiling, exportDensity)));
            Assert.That(diagnostics.IsWorkingScaleClamped, Is.EqualTo(expectClamp));
            Assert.That(diagnostics.Warning, Is.Null);
        });
    }

    [Test]
    public void At1Source_IsByteIdenticalToUnbounded_AtOutputScale1()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Bitmap at1 = RenderThroughMosaicAtScale1(EffectiveScale.At(1));
            using Bitmap unbounded = RenderThroughMosaicAtScale1(EffectiveScale.Unbounded);

            Assert.That(
                at1.GetPixelSpan().SequenceEqual(unbounded.GetPixelSpan()),
                Is.True,
                "At(1) source diverged from Unbounded at s_out == 1"
            );
        });
    }

    private static Bitmap RenderThroughMosaicAtScale1(EffectiveScale sourceScale)
    {
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(sourceScale),
            MosaicNode()
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            }
        );
        using RenderTarget target = RenderTarget.Create(120, 90)!;
        using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 1))
        {
            canvas.Clear(Colors.Black);
            renderer.Render(canvas);
        }

        return target.Snapshot();
    }

    // A 4x raster under a Mosaic capped to 2x keeps its own texel grid (#2723). Stripes one texel wide put white on the
    // texel each tile's centre falls in, the one starting there at a corner, and black on both neighbours, so a tile
    // that reads a neighbour turns black. Unsnapped, an odd tile's centre fell on a source texel corner and an even
    // tile's on the next corner. A raster on a grid shifted by a fractional offset checks the offset between grids.
    [TestCase(1.5f, false, 0f)]
    [TestCase(1.5f, true, 0f)]
    [TestCase(2f, false, 0f)]
    [TestCase(2f, true, 0f)]
    [TestCase(2f, false, 0.2f)]
    public void Mosaic_OverADenserRaster_TakesTheSourceTexelStartingAtEachTileCentre(
        float tile,
        bool alongY,
        float gridOffset
    )
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var bounds = new Rect(0, 0, 48, 48);
            var offset = new Vector(gridOffset, gridOffset);
            PixelSize size = PixelRect.FromRect(bounds.Translate(offset), 4).Size;
            using RenderTarget source = RenderTarget.Create(size.Width, size.Height)!;
            // Tile k's centre falls in texel 4 * tile * (k + 0.5) + floor(4 * gridOffset), of one parity for every k.
            int whiteParity = ((int)(2 * tile) + (int)MathF.Floor(4 * gridOffset)) % 2;
            int whiteTexels = 0;
            using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = false })
            {
                source.Value.Canvas.Clear(SKColors.Black);
                for (int texel = whiteParity; texel < size.Width; texel += 2, whiteTexels++)
                {
                    source.Value.Canvas.DrawRect(
                        alongY ? SKRect.Create(0, texel, size.Width, 1) : SKRect.Create(texel, 0, 1, size.Height),
                        paint
                    );
                }
            }

            using Bitmap texels = source.Snapshot();
            using var pipeline = ScaleRecordingTestHelper.Pipeline(
                new MaterializedSourceRenderNode(source, bounds, EffectiveScale.At(4), offset),
                MosaicNode(tile)
            );
            using var renderer = new RenderNodeRenderer(
                pipeline,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    OutputScale = 2,
                    MaxWorkingScale = 2,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );
            using RenderTarget target = RenderTarget.Create(96, 96)!;
            using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 2))
            {
                canvas.Clear(Colors.Black);
                renderer.Render(canvas);
            }

            using Bitmap actual = target.Snapshot();
            Assert.Multiple(() =>
            {
                Assert.That(
                    CountDarkPixels(texels),
                    Is.EqualTo((size.Width - whiteTexels) * size.Height),
                    "The fixture must alternate white and black on every source texel along the tested axis."
                );
                Assert.That(
                    CountDarkPixels(actual),
                    Is.Zero,
                    "Every tile must take the source texel that starts at its centre, not a neighbour."
                );
            });
        });
    }

    private static FilterEffectRenderNode MosaicNode(float tile)
    {
        var mosaic = new MosaicEffect();
        mosaic.TileSize.Value = new Size(tile, tile);
        mosaic.Origin.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
        return new FilterEffectRenderNode(mosaic.ToResource(CompositionContext.Default));
    }

    private static int CountDarkPixels(Bitmap bitmap)
    {
        ReadOnlySpan<ushort> pixels = bitmap.GetPixelSpan<ushort>();
        int dark = 0;
        for (int index = 0; index < pixels.Length; index += 4)
        {
            if ((float)BitConverter.UInt16BitsToHalf(pixels[index]) < 0.5f)
                dark++;
        }

        return dark;
    }

    [TestCase(0.5f, 2.0f, 4.0f)]
    [TestCase(2.0f, 2.0f, 1.0f)]
    [TestCase(1.0f, 2.0f, 2.0f)]
    [TestCase(0.25f, 1.0f, 4.0f)]
    public void TransformRenderNode_ScalesChildDensity_ByInverseScale(float scale, float density, float expected)
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new TransformRenderNode(Matrix.CreateScale(scale, scale), TransformOperator.Prepend),
            EffectiveScale.At(density)
        );

        Assert.That(measurement.EffectiveScale.IsUnbounded, Is.False);
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(expected).Within(1e-4),
            $"Scale({scale}) on At({density}) must resolve to At({expected}) (density = px / logical unit)"
        );
    }

    [Test]
    public void TransformRenderNode_AnisotropicScale_TakesDensestAxis()
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new TransformRenderNode(Matrix.CreateScale(0.5f, 0.25f), TransformOperator.Prepend),
            EffectiveScale.At(1)
        );

        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(4).Within(1e-4),
            "an anisotropic transform must project to the densest (most-shrunk) axis"
        );
    }

    [Test]
    public void TransformRenderNode_PureRotation_LeavesDensityUnchanged()
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new TransformRenderNode(Matrix.CreateRotation(MathF.PI / 4), TransformOperator.Prepend),
            EffectiveScale.At(2)
        );

        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(2).Within(1e-4),
            "a pure rotation must not change the supply density"
        );
    }

    [Test]
    public void TransformRenderNode_DegenerateScale_LeavesDensityUnchanged()
    {
        EffectiveScale zero = TransformRenderNode.RescaleDensity(EffectiveScale.At(2), Matrix.CreateScale(0, 0));
        Assert.That(zero.Value, Is.EqualTo(2).Within(1e-4));
        Assert.That(float.IsFinite(zero.Value), Is.True);

        EffectiveScale infinite = TransformRenderNode.RescaleDensity(
            EffectiveScale.At(2),
            Matrix.CreateScale(float.PositiveInfinity, float.PositiveInfinity)
        );
        Assert.That(
            infinite.Value,
            Is.EqualTo(2).Within(1e-4),
            "an infinite transform scale must not collapse the density to At(0)"
        );
    }

    [Test]
    public void TransformRenderNode_VectorChild_StaysUnbounded()
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new TransformRenderNode(Matrix.CreateScale(0.5f, 0.5f), TransformOperator.Prepend),
            EffectiveScale.Unbounded
        );

        Assert.That(
            measurement.EffectiveScale.IsUnbounded,
            Is.True,
            "a vector child must stay Unbounded through a transform"
        );
    }

    [Test]
    public void CustomTransformRenderNode_ScalesChildDensity_LikeTransformRenderNode()
    {
        Transform.Resource scale = new ScaleTransform(50, 50).ToResource(CompositionContext.Default);
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new DrawableGroup.CustomTransformRenderNode(
                scale,
                default,
                new Size(120, 90),
                AlignmentX.Left,
                AlignmentY.Top,
                new MemoryNode<Rect>(new Rect(0, 0, 120, 90))
            ),
            EffectiveScale.At(2)
        );

        Assert.That(
            measurement.EffectiveScale.IsUnbounded,
            Is.False,
            "the group/decorator transform dropped a concrete density to Unbounded"
        );
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(4).Within(1e-4),
            "CustomTransformRenderNode must rescale density by the inverse transform scale, like TransformRenderNode"
        );
    }

    [Test]
    public void CustomTransformRenderNode_VectorChild_StaysUnbounded()
    {
        Transform.Resource scale = new ScaleTransform(50, 50).ToResource(CompositionContext.Default);
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new DrawableGroup.CustomTransformRenderNode(
                scale,
                default,
                new Size(10, 10),
                AlignmentX.Left,
                AlignmentY.Top,
                new MemoryNode<Rect>(new Rect(0, 0, 10, 10))
            ),
            EffectiveScale.Unbounded
        );

        Assert.That(
            measurement.EffectiveScale.IsUnbounded,
            Is.True,
            "a vector child must stay Unbounded through the group/decorator transform"
        );
    }

    [Test]
    public void CustomTransformRenderNode_TargetScopeChild_ReplaysInsideTransform()
    {
        var domain = new Rect(0, 0, 120, 90);
        var clip = new RectClipRenderNode(domain, ClipOperation.Intersect);
        clip.AddChild(ScaleRecordingTestHelper.Source(EffectiveScale.At(1), domain));
        using var transform = new DrawableGroup.CustomTransformRenderNode(
            null,
            default,
            domain.Size,
            AlignmentX.Left,
            AlignmentY.Top,
            new MemoryNode<Rect>(domain)
        );
        transform.AddChild(clip);

        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.Measure(transform, targetDomain: domain);

        Assert.Multiple(() =>
        {
            Assert.That(measurement.OutputBounds, Is.EqualTo(domain));
            Assert.That(measurement.HasContributingValues, Is.True);
            Assert.That(measurement.HasTargetEffects, Is.True);
        });
    }

    [Test]
    public void CustomTransformRenderNode_FullTargetLayerChild_ReplaysInsideTransform()
    {
        var domain = new Rect(0, 0, 120, 90);
        using Transform.Resource translation = new TranslateTransform(10, 0).ToResource(CompositionContext.Default);
        var layer = new LayerRenderNode(default);
        layer.AddChild(new ClearRenderNode(Colors.White));
        using var transform = new DrawableGroup.CustomTransformRenderNode(
            translation,
            default,
            domain.Size,
            AlignmentX.Left,
            AlignmentY.Top,
            new MemoryNode<Rect>(domain)
        );
        transform.AddChild(layer);

        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.Measure(transform, targetDomain: domain);

        using var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Auxiliary,
                targetDomain: domain,
                cachePolicy: RenderCacheOptions.Disabled
            )
        );
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(transform);
        using (CompiledRenderRequest compiled = new RenderRequestCompiler().Compile(request, graph))
        {
            IReadOnlyDictionary<RenderFragmentId, RenderFragmentReference> references = graph.Fragments.ToDictionary(
                static fragment => fragment.Id!.Value,
                static fragment => fragment
            );
            RenderFragmentReference root = references[graph.PublicationRoots.Single()];
            RenderFragmentReference targetLayer = root.Inputs.Single();
            TargetScopePlan transformedScope = compiled.TargetDependencies.Scopes.Single(scope =>
                scope.OwnerFragmentId == root.Id
            );
            TargetScopePlan targetLayerScope = compiled.TargetDependencies.Scopes.Single(scope =>
                scope.OwnerFragmentId == targetLayer.Id
            );

            Assert.Multiple(() =>
            {
                Assert.That(root.Kind, Is.EqualTo(RenderFragmentKind.TargetScope));
                Assert.That(((TargetScopeRenderFragmentPayload)root.Payload!).Description.IsValueReplayMap, Is.True);
                Assert.That(root.CanBeUsedAsValueInput, Is.False);
                Assert.That(root.ContributesValuesToTarget, Is.False);
                Assert.That(targetLayer.Kind, Is.EqualTo(RenderFragmentKind.TargetLayerScope));
                Assert.That(
                    references.Values.Any(static reference =>
                        reference.Kind is RenderFragmentKind.Layer or RenderFragmentKind.OpaqueMap
                    ),
                    Is.False
                );
                Assert.That(targetLayerScope.ParentId, Is.EqualTo(transformedScope.Id));
                Assert.That(targetLayerScope.ResolvedDomain, Is.EqualTo(new Rect(-10, 0, 120, 90)));
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(measurement.OutputBounds, Is.EqualTo(domain));
            Assert.That(measurement.HasContributingValues, Is.False);
            Assert.That(measurement.HasTargetEffects, Is.True);
        });

        using var renderer = new RenderNodeRenderer(
            transform,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = domain,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            },
            new CpuRenderTargetFactory()
        );
        using RenderNodeRasterization rasterization = renderer.Rasterize();
        Bitmap bitmap = rasterization.Bitmap!;
        Span<ushort> row = bitmap.GetRow<ushort>((int)domain.Height / 2);
        float leftAlpha = (float)BitConverter.UInt16BitsToHalf(row[3]);
        float rightAlpha = (float)BitConverter.UInt16BitsToHalf(row[(((int)domain.Width - 1) * 4) + 3]);

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bounds, Is.EqualTo(domain));
            Assert.That(leftAlpha, Is.GreaterThan(0.99f));
            Assert.That(rightAlpha, Is.GreaterThan(0.99f));
        });
    }

    [TestCase(0.5f, 1.0f)]
    [TestCase(1.0f, 1.0f)]
    [TestCase(2.0f, 2.0f)]
    public void CustomThenSkiaChain_ReportsConcreteDensity_NotUnbounded(float density, float expectedW)
    {
        var group = new FilterEffectGroup();
        var mosaic = new MosaicEffect();
        mosaic.TileSize.Value = new Size(10, 10);
        var blur = new Blur();
        blur.Sigma.Value = new Size(3, 3);
        group.Children.Add(mosaic);
        group.Children.Add(blur);

        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new FilterEffectRenderNode(group.ToResource(CompositionContext.Default)),
            EffectiveScale.At(density)
        );

        Assert.That(measurement.HasFragments, Is.True, "the [Mosaic, Blur] chain dropped the input fragment");
        Assert.That(
            measurement.EffectiveScale.IsUnbounded,
            Is.False,
            "a flushed At(w) buffer behind a trailing Skia filter was over-reported as re-rasterizable Unbounded"
        );
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(expectedW).Within(1e-4),
            $"the [Mosaic, Blur] chain resolved the wrong working scale for At({density})"
        );
    }

    [Test]
    public void StrokeEffect_OverBudgetBounds_ClampsWorkingScaleBelowNominal_DoesNotThrow()
    {
        var pen = new Pen();
        pen.Thickness.Value = 8;
        pen.Brush.Value = Brushes.Red;
        var stroke = new StrokeEffect();
        stroke.Pen.Value = pen;
        stroke.Offset.Value = new Point(20000, 0);

        RenderNodeMeasurement measurement = default;
        Assert.DoesNotThrow(() =>
            measurement = ScaleRecordingTestHelper.MeasureThrough(
                new FilterEffectRenderNode(stroke.ToResource(CompositionContext.Default)),
                EffectiveScale.At(1)
            )
        );

        Assert.That(measurement.HasFragments, Is.True, "the over-budget StrokeEffect dropped its fragment");
        Assert.That(measurement.EffectiveScale.Value, Is.GreaterThan(0));
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.LessThan(1),
            "the over-budget stroke bounds did not clamp the working scale below the nominal 1.0"
        );
    }

    [TestCase(1.0f, 1.0f)]
    [TestCase(0.5f, 0.5f)]
    public void CustomRenderNode_OverridesSupplyDriven_WithClampToOutput(float outputScale, float expectedW)
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new ClampToOutputEscapeHatchNode(new MosaicEffect().ToResource(CompositionContext.Default)),
            EffectiveScale.At(2),
            outputScale
        );

        Assert.That(measurement.HasFragments, Is.True);
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(expectedW).Within(1e-4),
            "the custom render node did not apply its clamp-to-output working scale — the CreateRenderNode() escape hatch is broken"
        );
    }

    [Test]
    public void CustomWorkingScale_CanResolveBelowOutputScale()
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new ConstantWorkingScaleRenderNode(
                CreateIdentityShaderEffect().ToResource(CompositionContext.Default),
                0.5f
            ),
            EffectiveScale.At(1),
            outputScale: 1
        );

        Assert.That(
            measurement.EffectiveScale,
            Is.EqualTo(EffectiveScale.At(0.5f)),
            "an explicit Custom contract must not inherit the default output-scale floor"
        );
    }

    [Test]
    public void CustomWorkingScalePolicy_InvokesResolverOncePerBranchWithBranchBounds()
    {
        Rect firstInputBounds = new(2, 3, 20, 10);
        Rect secondInputBounds = new(100, 200, 8, 6);
        Rect firstBufferBounds = new(1, 2, 22, 12);
        Rect secondBufferBounds = new(99, 199, 10, 8);
        List<ScaleResolverObservation> observations = [];
        var policy = new FilterEffectWorkingScalePolicy(
            RenderScaleContract.Custom(observations, ObserveBranchWorkingScale)
        );

        EffectiveScale resolved = policy.Resolve(
            [EffectiveScale.At(0.5f), EffectiveScale.At(2)],
            [firstInputBounds, secondInputBounds],
            [firstBufferBounds, secondBufferBounds],
            outputScale: 1,
            maxWorkingScale: 4
        );

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(observations, Has.Count.EqualTo(2));
            Assert.That(
                observations.Select(static item => item.InputSupplies),
                Is.All.Matches<IReadOnlyList<EffectiveScale>>(static supplies => supplies is { Count: 1 })
            );
            Assert.That(
                observations.Select(static item => item.InputSupplies.Single()),
                Is.EqualTo(new[] { EffectiveScale.At(0.5f), EffectiveScale.At(2) })
            );
            Assert.That(
                observations.Select(static item => item.OutputBounds),
                Is.EqualTo(new[] { firstInputBounds, secondInputBounds })
            );
        });
    }

    [Test]
    public void EffectItemBufferBudgets_UseLocalOriginsAndIncludeIntermediateMaterializations()
    {
        Rect inputBounds = new(100, 20, 100, 10);
        var policy = new FilterEffectWorkingScalePolicy(RenderScaleContract.Custom(static _ => 2));

        using var localOriginContext = new FilterEffectContext(inputBounds);
        localOriginContext.AppendSkiaFilter(
            0,
            static (_, input, _) => input,
            static (_, bounds) => bounds.WithWidth(bounds.Width + (bounds.X == 0 ? 20_000 : 0))
        );
        Rect[] localOriginFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [inputBounds],
            localOriginContext.GetOrderedItems(),
            localOriginContext.Bounds
        );

        using var intermediateContext = new FilterEffectContext(inputBounds);
        intermediateContext.AppendSkiaFilter(
            0,
            static (_, input, _) => input,
            static (_, bounds) => bounds.WithWidth(20_000)
        );
        intermediateContext.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds.WithWidth(100));
        Rect[] intermediateFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [inputBounds],
            intermediateContext.GetOrderedItems(),
            intermediateContext.Bounds
        );

        Rect firstBounds = new(0, 0, 100, 10);
        Rect secondBounds = new(20_000, 0, 100, 10);
        Rect combinedBounds = firstBounds.Union(secondBounds);
        using var combinedContext = new FilterEffectContext(combinedBounds);
        combinedContext.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds);
        combinedContext.AppendSkiaFilter(0, static (_, input, _) => input, static (_, bounds) => bounds);
        Rect[] combinedFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [firstBounds, secondBounds],
            combinedContext.GetOrderedItems(),
            combinedContext.Bounds
        );

        Rect nonlinearFirstBounds = new(0, 0, 100, 10);
        Rect nonlinearSecondBounds = new(100, 0, 100, 10);
        using var nonlinearContext = new FilterEffectContext(nonlinearFirstBounds.Union(nonlinearSecondBounds));
        nonlinearContext.AppendSkiaFilter(
            0,
            static (_, input, _) => input,
            static (_, bounds) => bounds.WithWidth(bounds.Width + bounds.X)
        );
        nonlinearContext.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds);
        Rect[] nonlinearFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [nonlinearFirstBounds, nonlinearSecondBounds],
            nonlinearContext.GetOrderedItems(),
            nonlinearContext.Bounds
        );

        Rect largeInputBounds = new(50, 10, 20_000, 10);
        using var immediateCustomContext = new FilterEffectContext(largeInputBounds);
        immediateCustomContext.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds.WithWidth(100));
        Rect[] immediateCustomFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [largeInputBounds],
            immediateCustomContext.GetOrderedItems(),
            immediateCustomContext.Bounds
        );

        Rect fractionalInputBounds = new(100, 0, 8_192, 10);
        using var fractionalOriginContext = new FilterEffectContext(fractionalInputBounds);
        fractionalOriginContext.AppendSkiaFilter(
            0,
            static (_, input, _) => input,
            static (_, bounds) => bounds.X == 0 ? bounds.WithX(0.25f) : bounds
        );
        Rect[] fractionalOriginFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [fractionalInputBounds],
            fractionalOriginContext.GetOrderedItems(),
            fractionalOriginContext.Bounds
        );
        EffectiveScale fractionalOriginScale = policy.Resolve(
            [EffectiveScale.At(1)],
            [fractionalInputBounds],
            fractionalOriginFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );

        Rect retainedBackingInputBounds = new(0, 0, BufferDimensionBudget.EngineCeiling.MaxDimension, 1);
        Rect movedSemanticBounds = new(0.5f, 0, 1, 1);
        using var retainedBackingContext = new FilterEffectContext(retainedBackingInputBounds);
        retainedBackingContext.CustomEffect(0, static (_, _) => { }, (_, _) => movedSemanticBounds);
        Rect[] retainedBackingFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [retainedBackingInputBounds],
            retainedBackingContext.GetOrderedItems(),
            retainedBackingContext.Bounds
        );
        var unitScalePolicy = new FilterEffectWorkingScalePolicy(RenderScaleContract.Custom(static _ => 1));
        EffectiveScale retainedBackingScale = unitScalePolicy.Resolve(
            [EffectiveScale.At(1)],
            [retainedBackingInputBounds],
            retainedBackingFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );

        Rect retainedThenInflatedInputBounds = new(0, 0, BufferDimensionBudget.EngineCeiling.MaxDimension - 4, 1);
        Rect shrunkenSemanticBounds = new(0, 0, 1, 1);
        using var retainedThenInflatedContext = new FilterEffectContext(retainedThenInflatedInputBounds);
        retainedThenInflatedContext.CustomEffect(0, static (_, _) => { }, (_, _) => shrunkenSemanticBounds);
        retainedThenInflatedContext.AppendSkiaFilter(
            0,
            static (_, input, _) => input,
            static (_, bounds) => bounds.Inflate(new Thickness(3))
        );
        Rect[] retainedThenInflatedFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [retainedThenInflatedInputBounds],
            retainedThenInflatedContext.GetOrderedItems(),
            retainedThenInflatedContext.Bounds
        );
        EffectiveScale retainedThenInflatedScale = unitScalePolicy.Resolve(
            [EffectiveScale.At(1)],
            [retainedThenInflatedInputBounds],
            retainedThenInflatedFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );

        Rect negativeFractionalInputBounds = new(-0.25f, 0, BufferDimensionBudget.EngineCeiling.MaxDimension, 1);
        Rect integerMovedSemanticBounds = new(0, 0, 1, 1);
        using var negativeFractionalContext = new FilterEffectContext(negativeFractionalInputBounds);
        negativeFractionalContext.CustomEffect(0, static (_, _) => { }, (_, _) => integerMovedSemanticBounds);
        Rect[] negativeFractionalFootprints = FilterEffectWorkingScalePolicy.CalculateEffectItemBufferBounds(
            [negativeFractionalInputBounds],
            negativeFractionalContext.GetOrderedItems(),
            negativeFractionalContext.Bounds
        );
        EffectiveScale negativeFractionalScale = unitScalePolicy.Resolve(
            [EffectiveScale.At(1)],
            [negativeFractionalInputBounds],
            negativeFractionalFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );
        PixelRect negativeFractionalRaster = PixelRect.FromRect(negativeFractionalInputBounds, 1);
        float negativeFractionalOffsetX = negativeFractionalRaster.X - negativeFractionalInputBounds.X;

        EffectiveScale localOriginScale = policy.Resolve(
            [EffectiveScale.At(1)],
            [inputBounds],
            localOriginFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );
        EffectiveScale intermediateScale = policy.Resolve(
            [EffectiveScale.At(1)],
            [inputBounds],
            intermediateFootprints,
            outputScale: 1,
            maxWorkingScale: 4
        );

        Assert.Multiple(() =>
        {
            Assert.That(localOriginFootprints.Max(static bounds => bounds.Width), Is.EqualTo(20_100));
            Assert.That(
                localOriginScale.Value,
                Is.LessThan(1),
                "the runtime local-origin footprint must participate in the device-axis clamp"
            );
            Assert.That(intermediateFootprints.Max(static bounds => bounds.Width), Is.EqualTo(20_000));
            Assert.That(intermediateFootprints, Has.Some.Matches<Rect>(static bounds => bounds.Width == 100));
            Assert.That(
                intermediateScale.Value,
                Is.LessThan(1),
                "a large pre-Custom Flush footprint must not be lost when the final bounds shrink"
            );
            Assert.That(
                combinedFootprints.Max(static bounds => bounds.Width),
                Is.EqualTo(20_100),
                "an arbitrary Custom operation may combine branches, so later footprints must use aggregate bounds"
            );
            Assert.That(
                nonlinearFootprints.Max(static bounds => bounds.Width),
                Is.EqualTo(300),
                "Custom collapse must union transformed branch results, not transform the original sparse union once"
            );
            Assert.That(
                immediateCustomFootprints.Max(static bounds => bounds.Width),
                Is.EqualTo(20_000),
                "Custom performs a forced pre-callback Flush even without pending Skia work"
            );
            Assert.That(fractionalOriginFootprints, Has.Some.Matches<Rect>(static bounds => bounds.X == 0.25));
            Assert.That(
                fractionalOriginScale.Value,
                Is.LessThan(2),
                "a transformed fractional allocation origin can add one device pixel at the axis limit"
            );
            Assert.That(
                retainedBackingFootprints,
                Has.Some.Matches<Rect>(bounds =>
                    bounds.Position == movedSemanticBounds.Position
                    && bounds.Width == BufferDimensionBudget.EngineCeiling.MaxDimension
                ),
                "Custom may retain an input backing while moving or shrinking only its semantic bounds"
            );
            Assert.That(
                retainedBackingScale.Value,
                Is.LessThan(1),
                "a retained axis-limit backing moved to a fractional origin must reserve its extra device pixel"
            );
            Assert.That(
                retainedThenInflatedFootprints,
                Has.Some.Matches<Rect>(bounds => bounds.Width == BufferDimensionBudget.EngineCeiling.MaxDimension + 2),
                "a Skia operation after Custom must transform the retained physical backing, not only semantics"
            );
            Assert.That(
                retainedThenInflatedScale.Value,
                Is.LessThan(1),
                "the transformed retained backing must participate in the device-axis clamp"
            );
            Assert.That(
                negativeFractionalFootprints,
                Has.Some.Matches<Rect>(bounds =>
                    bounds.X == integerMovedSemanticBounds.X + negativeFractionalOffsetX
                    && bounds.Width == negativeFractionalRaster.Width
                ),
                "reanchoring a retained backing must preserve its raster-to-semantic origin offset"
            );
            Assert.That(
                negativeFractionalScale.Value,
                Is.LessThan(1),
                "a retained fractional raster offset can add one pixel after Custom repositions semantics"
            );
        });
    }

    [Test]
    public void VectorWorkingScale_FallsBackToOutputScaleWhenEveryBranchIsUnbounded()
    {
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            new VectorWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default)),
            EffectiveScale.Unbounded,
            outputScale: 1.5f
        );

        Assert.That(measurement.EffectiveScale, Is.EqualTo(EffectiveScale.At(1.5f)));
    }

    [Test]
    public void NoOpEffect_DoesNotEvaluateUnobservedWorkingScaleHookOrResolver()
    {
        using var node = new ThrowingWorkingScaleRenderNode(
            new FilterEffectGroup().ToResource(CompositionContext.Default)
        );

        RenderNodeMeasurement measurement = default;
        Assert.DoesNotThrow(() => measurement = ScaleRecordingTestHelper.MeasureThrough(node, EffectiveScale.At(2)));

        Assert.Multiple(() =>
        {
            Assert.That(measurement.EffectiveScale, Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(node.HookCalls, Is.Zero);
            Assert.That(node.ResolverCalls, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NoOpEffect_DoesNotCommitFiniteOrOwningTargetIsolation(bool owningTargetDomain)
    {
        Rect bounds = new(2, 3, 12, 8);
        Rect targetDomain = new(0, 0, 24, 16);
        RenderExecutionStatistics baseline = RasterizeForStatistics(
            new TargetCommandSourceRenderNode(bounds, owningTargetDomain),
            targetDomain
        );
        var owned = new FailureTestDisposable();
        var noOp = new WorkingScaleProbeEffect(context => _ = context.Own(owned));
        RenderExecutionStatistics filtered = RasterizeForStatistics(
            ScaleRecordingTestHelper.Pipeline(
                new TargetCommandSourceRenderNode(bounds, owningTargetDomain),
                new FilterEffectRenderNode(noOp.ToResource(CompositionContext.Default))
            ),
            targetDomain
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                filtered.IntermediateTargetAcquisitions,
                Is.EqualTo(baseline.IntermediateTargetAcquisitions),
                "a no-op effect must not commit an extra GPU pass"
            );
            Assert.That(
                filtered.ShaderRunExecutions,
                Is.EqualTo(baseline.ShaderRunExecutions),
                "a no-op effect must not commit an extra shader run"
            );
            Assert.That(
                owned.DisposeCalls,
                Is.EqualTo(1),
                "a no-op effect must roll back resources that never enter the committed request"
            );
        });
    }

    [TestCase(2f, 24, 16)]
    [TestCase(0.5f, 7, 5, TestName = "CustomWorkingScale_EffectItemOperationPreservesSubOutputScale")]
    public void EffectItem_MaterializesUnboundedInputAtResolvedFragmentScale(
        float workingScale,
        int expectedDeviceWidth,
        int expectedDeviceHeight
    )
    {
        float observedWorkingScale = 0;
        PixelRect observedDeviceBounds = default;
        Rect bounds = new(3, 5, 12, 8);
        var effect = new WorkingScaleProbeEffect(context => context.Brightness(0.75f));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, bounds, session =>
            {
                observedWorkingScale = session.OutputPlacement.Scale.Value;
                observedDeviceBounds = session.OutputPlacement.DeviceBounds;
            }),
            new ConstantWorkingScaleRenderNode(effect.ToResource(CompositionContext.Default), workingScale)
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                OutputScale = 1,
                TargetDomain = bounds,
            },
            new CpuRenderTargetFactory()
        );

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(measurement.EffectiveScale, Is.EqualTo(EffectiveScale.At(workingScale)));
            Assert.That(observedWorkingScale, Is.EqualTo(workingScale));
            Assert.That(observedDeviceBounds, Is.EqualTo(PixelRect.FromRect(bounds, workingScale)));
            Assert.That(
                observedDeviceBounds.Size,
                Is.EqualTo(new PixelSize(expectedDeviceWidth, expectedDeviceHeight))
            );
        });
    }

    [TestCase(2f, 2f)]
    [TestCase(1.5f, 1.5f)]
    public void UnboundedFanOut_MaterializesOnceAtHighestConsumerDensity(
        float maxWorkingScale,
        float expectedWorkingScale
    )
    {
        var observedWorkingScales = new List<float>();
        Rect bounds = new(0, 0, 12, 8);
        using var node = new DivergentScaleFanOutNode(bounds, observedWorkingScales);
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                OutputScale = 1,
                MaxWorkingScale = maxWorkingScale,
                TargetDomain = bounds,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(
                observedWorkingScales,
                Is.EqualTo(new[] { expectedWorkingScale }),
                "A shared vector producer must select the highest downstream density before memoization."
            );
        });
    }

    [Test]
    public void TargetCommand_UnboundedLayerUsesDensestConcreteInputSupply()
    {
        EffectiveScale observedScale = EffectiveScale.Unbounded;
        Rect bounds = new(0, 0, 12, 8);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(2), bounds),
            new LayerTargetCommandProbeNode(bounds, scale => observedScale = scale)
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                OutputScale = 1,
                TargetDomain = bounds,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(observedScale, Is.EqualTo(EffectiveScale.At(2)));
        });
    }

    [Test]
    public void FiniteLayerCache_LargeDomainUsesAllocationClampedDensityAcrossColdAndWarmFrames()
    {
        var childBounds = new Rect(0, 0, 64, 1);
        var layerDomain = new Rect(0, 0, 10_000, 1);
        const float requestedDensity = 2;
        float expectedDensity = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(layerDomain, requestedDensity);
        var observedWorkingScales = new List<float>();
        RenderNode source = ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, childBounds, session =>
            observedWorkingScales.Add(session.OutputPlacement.Scale.Value)
        );
        RenderNode layer = ScaleRecordingTestHelper.Layer(layerDomain);
        FailureTestSupport.WarmForCacheCapture(layer);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, layer);
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
                OutputScale = requestedDensity,
                MaxWorkingScale = requestedDensity,
                TargetDomain = childBounds,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization warm = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(expectedDensity, Is.LessThan(requestedDensity));
            Assert.That(cold.IsEmpty, Is.False);
            Assert.That(warm.IsEmpty, Is.False);
            Assert.That(observedWorkingScales, Has.Count.EqualTo(1));
            Assert.That(observedWorkingScales.Single(), Is.EqualTo(expectedDensity).Within(1e-4));
            Assert.That(layer.Cache.IsCached, Is.True);
            Assert.That(layer.Cache.CurrentCacheIdentity().Density, Is.EqualTo(expectedDensity));
        });
    }

    [Test]
    public void FiniteLayerCache_SmallRoiUsesFullDomainForCacheRules()
    {
        var childBounds = new Rect(0, 0, 64, 1);
        var layerDomain = new Rect(0, 0, 10_000, 1);
        var requestedRegion = new Rect(0, 0, 1, 1);
        const float requestedDensity = 2;
        int executeCount = 0;
        RenderNode source = ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, childBounds, _ => executeCount++);
        RenderNode layer = ScaleRecordingTestHelper.Layer(layerDomain);
        FailureTestSupport.WarmForCacheCapture(layer);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, layer);
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = new RenderCacheOptions(true, new RenderCacheRules(MaxPixels: 1_000, MinPixels: 1)),
                OutputScale = requestedDensity,
                MaxWorkingScale = requestedDensity,
                TargetDomain = childBounds,
                RequestedRegion = requestedRegion,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization first = renderer.Rasterize();
        using RenderNodeRasterization second = renderer.Rasterize();

        float expectedDensity = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(layerDomain, requestedDensity);
        PixelSize allocationSize = PixelRect.FromRect(layerDomain, expectedDensity).Size;
        Assert.Multiple(() =>
        {
            Assert.That(requestedRegion.Width * requestedRegion.Height, Is.LessThan(1_000));
            Assert.That((long)allocationSize.Width * allocationSize.Height, Is.GreaterThan(1_000));
            Assert.That(first.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(second.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(executeCount, Is.EqualTo(2));
            Assert.That(layer.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void MaterializedInputCache_InBudgetTargetUsesActualDensityOnWarmHit()
    {
        var bounds = new Rect(0, 0, 8_000, 1);
        EffectiveScale sourceScale = EffectiveScale.At(2);
        PixelRect sourceDeviceBounds = PixelRect.FromRect(bounds, sourceScale.Value);
        using RenderTarget source = new CpuRenderTarget(sourceDeviceBounds.Width, sourceDeviceBounds.Height);
        using var node = new MaterializedSourceRenderNode(source, bounds, sourceScale);
        FailureTestSupport.WarmForCacheCapture(node);
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
                OutputScale = 1,
                MaxWorkingScale = 4,
                TargetDomain = bounds,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization warm = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(
                sourceDeviceBounds.Width,
                Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension)
            );
            Assert.That(cold.IsEmpty, Is.False);
            Assert.That(warm.IsEmpty, Is.False);
            Assert.That(node.Cache.IsCached, Is.True);
            Assert.That(node.Cache.CurrentCacheIdentity().Density, Is.EqualTo(sourceScale.Value));
            Assert.That(warm.Bitmap!.GetPixelSpan().SequenceEqual(cold.Bitmap!.GetPixelSpan()), Is.True);
        });
    }

    [Test]
    public void MaterializedInputOpacityCache_NormalizesOversizedSupplyBeforeColdWarmCapture()
    {
        var bounds = new Rect(0, 0, 10_000, 1);
        EffectiveScale sourceScale = EffectiveScale.At(2);
        float expectedDensity = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(bounds, sourceScale.Value);
        PixelRect sourceDeviceBounds = PixelRect.FromRect(bounds, sourceScale.Value);
        using RenderTarget source = new CpuRenderTarget(sourceDeviceBounds.Width, sourceDeviceBounds.Height);
        var materializedInput = new MaterializedSourceRenderNode(source, bounds, sourceScale);
        var opacity = new OpacityRenderNode(2);
        FailureTestSupport.WarmForCacheCapture(opacity);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(materializedInput, opacity);
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
                OutputScale = 1,
                MaxWorkingScale = 4,
                TargetDomain = bounds,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization warm = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(sourceDeviceBounds.Width, Is.GreaterThan(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(expectedDensity, Is.LessThan(sourceScale.Value));
            Assert.That(cold.IsEmpty, Is.False);
            Assert.That(warm.IsEmpty, Is.False);
            Assert.That(opacity.Cache.IsCached, Is.True);
            Assert.That(opacity.Cache.CurrentCacheIdentity().Density, Is.EqualTo(expectedDensity));
            Assert.That(warm.Bitmap!.GetPixelSpan().SequenceEqual(cold.Bitmap!.GetPixelSpan()), Is.True);
        });
    }

    [Test]
    public void MaterializedInputCache_OversizedTargetBypassesCaptureAcrossRepeatedFrames()
    {
        var bounds = new Rect(0, 0, 10_000, 1);
        EffectiveScale sourceScale = EffectiveScale.At(2);
        PixelRect sourceDeviceBounds = PixelRect.FromRect(bounds, sourceScale.Value);
        using RenderTarget source = new CpuRenderTarget(sourceDeviceBounds.Width, sourceDeviceBounds.Height);
        using var node = new MaterializedSourceRenderNode(source, bounds, sourceScale);
        FailureTestSupport.WarmForCacheCapture(node);
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
                OutputScale = 1,
                MaxWorkingScale = 4,
                TargetDomain = bounds,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization first = renderer.Rasterize();
        using RenderNodeRasterization second = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(sourceDeviceBounds.Width, Is.GreaterThan(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(first.IsEmpty, Is.False);
            Assert.That(second.IsEmpty, Is.False);
            Assert.That(node.Cache.IsCached, Is.False);
            Assert.That(second.Bitmap!.GetPixelSpan().SequenceEqual(first.Bitmap!.GetPixelSpan()), Is.True);
        });
    }

    [Test]
    public void MaterializedInputCache_SmallRoiUsesFullCaptureFootprintForCacheRules()
    {
        var bounds = new Rect(0, 0, 64, 64);
        var requestedRegion = new Rect(0, 0, 1, 1);
        EffectiveScale sourceScale = EffectiveScale.At(1);
        PixelRect sourceDeviceBounds = PixelRect.FromRect(bounds, sourceScale.Value);
        using RenderTarget source = new CpuRenderTarget(sourceDeviceBounds.Width, sourceDeviceBounds.Height);
        using var node = new MaterializedSourceRenderNode(source, bounds, sourceScale);
        FailureTestSupport.WarmForCacheCapture(node);
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = new RenderCacheOptions(true, new RenderCacheRules(MaxPixels: 1_000, MinPixels: 1)),
                OutputScale = 1,
                MaxWorkingScale = 1,
                TargetDomain = bounds,
                RequestedRegion = requestedRegion,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization first = renderer.Rasterize();
        using RenderNodeRasterization second = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(requestedRegion.Width * requestedRegion.Height, Is.LessThan(1_000));
            Assert.That(sourceDeviceBounds.Width * sourceDeviceBounds.Height, Is.GreaterThan(1_000));
            Assert.That(first.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(second.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void EffectItem_PlannedScaleMatchesIntermediateFlushRuntimeScale()
    {
        float observedSourceScale = 0;
        Rect bounds = new(100, 20, 100, 10);
        Rect intermediateFootprint = new(0, 0, 20_000, 10);
        float widthOnlyClamp = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(intermediateFootprint, 2);
        s_effectItemCustomWorkingScale = 0;
        var effect = new WorkingScaleProbeEffect(context =>
        {
            context.AppendSkiaFilter(
                0,
                static (_, input, _) => SKImageFilter.CreateBlur(1, 1, input),
                static (_, current) => current.WithWidth(20_000)
            );
            context.CustomEffect(0, RecordAndShrinkEffectItemTargets, static (_, current) => current.WithWidth(100));
        });
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, bounds, session =>
                observedSourceScale = session.OutputPlacement.Scale.Value
            ),
            new ConstantWorkingScaleRenderNode(effect.ToResource(CompositionContext.Default), 2)
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                OutputScale = 1,
                TargetDomain = bounds,
            },
            new CpuRenderTargetFactory()
        );

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization result = renderer.Rasterize();
        float plannedScale = measurement.EffectiveScale.Value;

        // Planning clamps to the engine ceiling and allocation to this device's limit, so pin that the buffer
        // fits rather than re-deriving the density.
        int deviceBudget = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension;
        int itemBufferWidth = (int)MathF.Ceiling(intermediateFootprint.Width * s_effectItemCustomWorkingScale);

        Assert.Multiple(() =>
        {
            Assert.That(plannedScale, Is.LessThanOrEqualTo(widthOnlyClamp));
            Assert.That(plannedScale, Is.LessThan(1), "the fixture must clamp below OutputScale");
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(measurement.EffectiveScale.IsUnbounded, Is.False);
            Assert.That(observedSourceScale, Is.EqualTo(plannedScale));
            Assert.That(
                s_effectItemCustomWorkingScale,
                Is.LessThanOrEqualTo(plannedScale),
                "the allocation site may reduce the planned density but must never raise it"
            );
            Assert.That(
                itemBufferWidth,
                Is.LessThanOrEqualTo(deviceBudget),
                "the density the item ran at has to produce a buffer this device can attach"
            );
            if (deviceBudget >= BufferDimensionBudget.EngineCeiling.MaxDimension)
            {
                Assert.That(
                    s_effectItemCustomWorkingScale,
                    Is.EqualTo(plannedScale),
                    "a device that reaches the engine ceiling has nothing left to clamp"
                );
            }
        });
    }

    [Test]
    public void EffectItem_MultiInputClampUsesEachBufferInsteadOfSparseUnion()
    {
        Rect firstBounds = new(0, 0, 100, 100);
        Rect secondBounds = new(100_000, 0, 100, 100);
        var observedSources = new List<(float WorkingScale, PixelRect DeviceBounds)>();
        var effect = new WorkingScaleProbeEffect(context => context.Brightness(0.75f));
        using var pipeline = ScaleRecordingTestHelper.MultiInputPipeline(
            [
                ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, firstBounds, session =>
                    observedSources.Add((session.OutputPlacement.Scale.Value, session.OutputPlacement.DeviceBounds))
                ),
                ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded, secondBounds, session =>
                    observedSources.Add((session.OutputPlacement.Scale.Value, session.OutputPlacement.DeviceBounds))
                ),
            ],
            new ConstantWorkingScaleRenderNode(effect.ToResource(CompositionContext.Default), 2)
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                RequestedRegion = firstBounds,
                MaxWorkingScale = 4,
            },
            new CpuRenderTargetFactory()
        );

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization raster = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(raster.IsEmpty, Is.False);
            Assert.That(measurement.OutputBounds, Is.EqualTo(firstBounds.Union(secondBounds)));
            Assert.That(
                measurement.EffectiveScale,
                Is.EqualTo(EffectiveScale.At(2)),
                "the empty gap between independent buffers must not consume the dimension budget"
            );
            Assert.That(
                observedSources,
                Has.Count.EqualTo(1),
                "the backward region excludes the buffer that cannot reach the requested region"
            );
            Assert.That(observedSources.Select(static item => item.WorkingScale), Is.All.EqualTo(2));
            Assert.That(
                observedSources.Select(static item => item.DeviceBounds),
                Is.EqualTo(new[] { PixelRect.FromRect(firstBounds, 2) })
            );
        });
    }

    [Test]
    public void CustomWorkingScale_NoOp_DoesNotRecordOrPlanAnExtraBoundary()
    {
        RenderExecutionStatistics baseline = RasterizeForStatistics(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(2))
        );
        RenderExecutionStatistics filtered = RasterizeForStatistics(
            ScaleRecordingTestHelper.Pipeline(
                ScaleRecordingTestHelper.Source(EffectiveScale.At(2)),
                new ClampToOutputEscapeHatchNode(new FilterEffectGroup().ToResource(CompositionContext.Default))
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                filtered.IntermediateTargetAcquisitions,
                Is.EqualTo(baseline.IntermediateTargetAcquisitions),
                "a no-op clamp must not commit an extra GPU pass"
            );
            Assert.That(
                filtered.ShaderRunExecutions,
                Is.EqualTo(baseline.ShaderRunExecutions),
                "a no-op clamp must not commit an extra shader run"
            );
        });
    }

    [Test]
    public void CustomWorkingScale_CurrentPixelShader_DoesNotAddAnOpaqueMapPass()
    {
        var baselineEffect = CreateIdentityShaderEffect();
        RenderExecutionStatistics baseline = RasterizeForStatistics(
            ScaleRecordingTestHelper.Pipeline(
                ScaleRecordingTestHelper.Source(EffectiveScale.At(1)),
                new FilterEffectRenderNode(baselineEffect.ToResource(CompositionContext.Default))
            )
        );
        var effect = CreateIdentityShaderEffect();
        RenderExecutionStatistics snapshot = RasterizeForStatistics(
            ScaleRecordingTestHelper.Pipeline(
                ScaleRecordingTestHelper.Source(EffectiveScale.At(1)),
                new ConstantWorkingScaleRenderNode(effect.ToResource(CompositionContext.Default), 2)
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                snapshot.ShaderRunExecutions,
                Is.EqualTo(baseline.ShaderRunExecutions),
                "the working-scale hook must not add an opaque identity-map pass"
            );
            Assert.That(
                snapshot.FusedShaderRunExecutions,
                Is.EqualTo(baseline.FusedShaderRunExecutions),
                "the working-scale hook must not add an opaque identity-map pass"
            );
        });
    }

    [Test]
    public void CustomWorkingScale_CurrentPixelShader_ProducesDeclaredDensityAndDeviceFootprint()
    {
        EffectiveScale observedInputScale = default;
        PixelRect observedInputDeviceBounds = default;
        float observedWorkingScale = default;
        PixelRect observedOutputDeviceBounds = default;
        Rect bounds = new(3, 5, 12, 8);
        var effect = new WorkingScaleProbeEffect(context =>
        {
            context.Shader(ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
            context.Geometry(
                GeometryDescription.CreateRequestLocal(
                    session =>
                    {
                        observedInputScale = session.Input.Placement.Scale;
                        observedInputDeviceBounds = session.Input.Placement.DeviceBounds;
                        observedWorkingScale = session.OutputPlacement.Scale.Value;
                        observedOutputDeviceBounds = session.OutputPlacement.DeviceBounds;
                        session.Canvas.Use(session.Input.Draw);
                    },
                    RenderBoundsContract.Identity,
                    RenderHitTestContract.AnyInput
                )
            );
        });
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), bounds),
            new ConstantWorkingScaleRenderNode(effect.ToResource(CompositionContext.Default), 2)
        );
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            },
            new CpuRenderTargetFactory()
        );

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(observedInputScale, Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(observedWorkingScale, Is.EqualTo(2));
            Assert.That(observedInputDeviceBounds, Is.EqualTo(PixelRect.FromRect(bounds, 2)));
            Assert.That(observedOutputDeviceBounds, Is.EqualTo(PixelRect.FromRect(bounds, 2)));
            Assert.That(observedInputDeviceBounds.Size, Is.EqualTo(new PixelSize(24, 16)));
        });
    }

    [Test]
    public void FusionPlanner_SplitsConcreteScaleTransitionsButPreservesSafeFusion()
    {
        using var mismatch = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1)),
            new ConstantWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default), 2),
            new ConstantWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default), 1)
        );
        using CompiledRenderRequest mismatchRequest = Compile(mismatch);

        using var sameDensity = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1)),
            new ConstantWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default), 2),
            new ConstantWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default), 2)
        );
        using CompiledRenderRequest sameDensityRequest = Compile(sameDensity);

        using var adoptedVector = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.Unbounded),
            new DirectShaderRenderNode(),
            new ConstantWorkingScaleRenderNode(CreateIdentityShaderEffect().ToResource(CompositionContext.Default), 2)
        );
        using CompiledRenderRequest adoptedVectorRequest = Compile(adoptedVector);

        Assert.Multiple(() =>
        {
            Assert.That(mismatchRequest.ExecutionPlan.ShaderRuns.Count(), Is.EqualTo(2));
            Assert.That(
                mismatchRequest.ExecutionPlan.ShaderRuns,
                Has.All.Matches<CompiledShaderRun>(static run => run is { StageFragmentIndices.Length: 1 })
            );
            Assert.That(
                mismatchRequest.ExecutionPlan.ShaderRuns.Last().GetInput(mismatchRequest.Graph),
                Is.SameAs(mismatchRequest.ExecutionPlan.ShaderRuns.First().GetOutput(mismatchRequest.Graph))
            );
            Assert.That(
                sameDensityRequest.ExecutionPlan.ShaderRuns.Single().StageFragmentIndices,
                Has.Length.EqualTo(2)
            );
            Assert.That(
                adoptedVectorRequest.ExecutionPlan.ShaderRuns.Single().StageFragmentIndices,
                Has.Length.EqualTo(2),
                "an Unbounded predecessor may adopt its concrete successor's density without a split"
            );
        });
    }

    [Test]
    public void FusedShaderBinders_ObserveStageLocalScaleContext_WithDisabledParity()
    {
        Rect bounds = new(3, 5, 12, 8);
        var enabledObservations = new List<ShaderContextObservation>();
        using var enabledNode = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), bounds),
            new ConstantWorkingScaleRenderNode(
                CreateContextProbeEffect(enabledObservations).ToResource(CompositionContext.Default),
                2
            ),
            new FilterEffectRenderNode(
                CreateContextProbeEffect(enabledObservations).ToResource(CompositionContext.Default)
            )
        );
        using var enabled = CreateCpuRenderer(enabledNode, bounds, FusionMode.Enabled);

        var disabledObservations = new List<ShaderContextObservation>();
        using var disabledNode = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), bounds),
            new ConstantWorkingScaleRenderNode(
                CreateContextProbeEffect(disabledObservations).ToResource(CompositionContext.Default),
                2
            ),
            new FilterEffectRenderNode(
                CreateContextProbeEffect(disabledObservations).ToResource(CompositionContext.Default)
            )
        );
        using var disabled = CreateCpuRenderer(disabledNode, bounds, FusionMode.Disabled);

        using RenderNodeRasterization enabledRaster = enabled.Rasterize();
        using RenderNodeRasterization disabledRaster = disabled.Rasterize();

        Assert.That(enabledRaster.Bitmap, Is.Not.Null);
        Assert.That(disabledRaster.Bitmap, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(enabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(1));
            Assert.That(enabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1));
            Assert.That(disabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(2));
            Assert.That(disabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.Zero);
            Assert.That(enabledObservations, Is.EqualTo(disabledObservations));
            Assert.That(
                enabledObservations.Select(static item => item.InputEffectiveScale),
                Is.EqualTo(new[] { EffectiveScale.At(1), EffectiveScale.At(2) })
            );
            Assert.That(enabledObservations.Select(static item => item.WorkingScale), Is.EqualTo(new[] { 2f, 2f }));
            Assert.That(
                enabledObservations.Select(static item => item.DeviceBounds),
                Is.All.EqualTo(PixelRect.FromRect(bounds, 2))
            );
            Assert.That(
                enabledRaster.Bitmap!.GetPixelSpan().SequenceEqual(disabledRaster.Bitmap!.GetPixelSpan()),
                Is.True
            );
        });
    }

    [Test]
    public void FusedShaderBinders_ObserveRuntimeClampedScaleContext_WithDisabledParity()
    {
        Rect bounds = new(0, 0, 10_000, 1);
        EffectiveScale sourceScale = EffectiveScale.At(2);
        PixelRect sourceDeviceBounds = PixelRect.FromRect(bounds, sourceScale.Value);
        float clampedScale = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(bounds, sourceScale.Value);
        PixelRect clampedDeviceBounds = PixelRect.FromRect(bounds, clampedScale);
        using RenderTarget source = new CpuRenderTarget(sourceDeviceBounds.Width, sourceDeviceBounds.Height);

        var enabledObservations = new List<ShaderContextObservation>();
        using var enabledNode = ScaleRecordingTestHelper.Pipeline(
            new MaterializedSourceRenderNode(source, bounds, sourceScale),
            new DirectShaderRenderNode(CreateContextProbeShaderDescription(enabledObservations)),
            new DirectShaderRenderNode(CreateContextProbeShaderDescription(enabledObservations))
        );
        using var enabled = CreateCpuRenderer(enabledNode, bounds, FusionMode.Enabled);

        var disabledObservations = new List<ShaderContextObservation>();
        using var disabledNode = ScaleRecordingTestHelper.Pipeline(
            new MaterializedSourceRenderNode(source, bounds, sourceScale),
            new DirectShaderRenderNode(CreateContextProbeShaderDescription(disabledObservations)),
            new DirectShaderRenderNode(CreateContextProbeShaderDescription(disabledObservations))
        );
        using var disabled = CreateCpuRenderer(disabledNode, bounds, FusionMode.Disabled);

        using RenderNodeRasterization enabledRaster = enabled.Rasterize();
        using RenderNodeRasterization disabledRaster = disabled.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(
                clampedScale,
                Is.LessThan(sourceScale.Value),
                "the fixture must exceed the per-buffer device-axis limit"
            );
            Assert.That(enabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(1));
            Assert.That(enabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1));
            Assert.That(disabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(2));
            Assert.That(disabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.Zero);
            Assert.That(enabledObservations, Is.EqualTo(disabledObservations));
            Assert.That(
                enabledObservations.Select(static item => item.InputEffectiveScale),
                Is.EqualTo(new[] { sourceScale, EffectiveScale.At(clampedScale) })
            );
            Assert.That(enabledObservations.Select(static item => item.WorkingScale), Is.All.EqualTo(clampedScale));
            Assert.That(
                enabledObservations.Select(static item => item.DeviceBounds),
                Is.All.EqualTo(clampedDeviceBounds)
            );
            Assert.That(
                enabledRaster.Bitmap!.GetPixelSpan().SequenceEqual(disabledRaster.Bitmap!.GetPixelSpan()),
                Is.True
            );
        });
    }

    [Test]
    public void StructuralPlanCache_RecompilesWhenScaleCompatibilityChanges()
    {
        Rect bounds = new(0, 0, 12, 8);
        using var node = new MutableScaleFusionNode(bounds, density: 1);
        using var renderer = CreateCpuRenderer(node, bounds, FusionMode.Enabled);

        using (renderer.Rasterize())
        {
            Assert.That(renderer.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1));
        }

        node.UpdateDensity(2);
        using (renderer.Rasterize())
        {
            Assert.That(renderer.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(2));
            Assert.That(renderer.LastExecutionStatistics.FusedShaderRunExecutions, Is.Zero);
        }

        Assert.Multiple(() =>
        {
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Misses, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Replacements, Is.EqualTo(1));
            Assert.That(renderer.StructuralPlanCacheStatistics.Hits, Is.Zero);
        });
    }

    private static RenderExecutionStatistics RasterizeForStatistics(RenderNode root, Rect? targetDomain = null)
    {
        RenderExecutionStatistics statistics = default;
        using (root)
        using (
            var renderer = new RenderNodeRenderer(
                root,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                    TargetDomain = targetDomain,
                },
                new CpuRenderTargetFactory()
            )
        )
        using (renderer.Rasterize())
        {
            statistics = renderer.LastExecutionStatistics;
        }

        return statistics;
    }

    private static WorkingScaleProbeEffect CreateIdentityShaderEffect() =>
        new(static context =>
            context.Shader(ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"))
        );

    private static WorkingScaleProbeEffect CreateContextProbeEffect(
        ICollection<ShaderContextObservation> observations
    ) => new(context => context.Shader(CreateContextProbeShaderDescription(observations)));

    private static ShaderDescription CreateContextProbeShaderDescription(
        ICollection<ShaderContextObservation> observations
    ) =>
        ShaderDescription.CurrentPixel(
            "uniform float gain; half4 apply(half4 color) { return color * gain; }",
            bindings => bindings.Uniform("gain", 1f, (writer, _, execution) =>
                {
                    observations.Add(ShaderContextObservation.Capture(execution));
                    writer.Set(1f);
                })
        );

    private static RenderNodeRenderer CreateCpuRenderer(RenderNode node, Rect targetDomain, FusionMode fusionMode) =>
        new(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                OutputScale = 1,
                MaxWorkingScale = 4,
                TargetDomain = targetDomain,
                FusionMode = fusionMode,
            },
            new CpuRenderTargetFactory()
        );

    private static CompiledRenderRequest Compile(RenderNode node)
    {
        var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Auxiliary,
                outputScale: 1,
                maxWorkingScale: 4,
                fusionMode: FusionMode.Enabled
            )
        );
        try
        {
            RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(node);
            return new RenderRequestCompiler().Compile(request, graph);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private sealed class ConstantWorkingScaleRenderNode : FilterEffectRenderNode
    {
        private readonly RenderScaleContract _scale;

        public ConstantWorkingScaleRenderNode(FilterEffect.Resource effect, float scale)
            : base(effect)
        {
            _scale = RenderScaleContract.Custom(new ScaleRecordingTestHelper.FixedScaleResolver(scale).Resolve);
        }

        protected override RenderScaleContract? GetWorkingScaleContract() => _scale;
    }

    private sealed class VectorWorkingScaleRenderNode(FilterEffect.Resource effect) : FilterEffectRenderNode(effect)
    {
        protected override RenderScaleContract? GetWorkingScaleContract() => RenderScaleContract.Vector;
    }

    private sealed class PreserveWorkingScaleRenderNode(FilterEffect.Resource effect) : FilterEffectRenderNode(effect)
    {
        protected override RenderScaleContract? GetWorkingScaleContract() => RenderScaleContract.PreserveInputSupply;
    }

    private sealed class ThrowingWorkingScaleRenderNode : FilterEffectRenderNode
    {
        private readonly ResolverCallLog _log = new();
        private readonly RenderScaleContract _scale;

        public ThrowingWorkingScaleRenderNode(FilterEffect.Resource effect)
            : base(effect) => _scale = RenderScaleContract.Custom(_log, ThrowWorkingScaleResolver);

        public int HookCalls { get; private set; }

        public int ResolverCalls => _log.Calls;

        protected override RenderScaleContract? GetWorkingScaleContract()
        {
            HookCalls++;
            return _scale;
        }
    }

    private sealed class ResolverCallLog
    {
        public int Calls { get; private set; }

        public void Record() => Calls++;
    }

    private sealed class TargetCommandSourceRenderNode(Rect bounds, bool owningTargetDomain) : RenderNode
    {
        private readonly TargetCommandDescription _description = TargetCommandDescription.Create(
            new TargetCommandSourceIdentity(bounds, owningTargetDomain),
            static (session, _) => session.Canvas.Use(static _ => { }),
            owningTargetDomain ? TargetRegion.Full : TargetRegion.Region(bounds),
            bounds,
            RenderHitTestContract.None
        );

        public override void Process(RenderNodeContext context) =>
            context.Publish(context.TargetCommand([], _description));
    }

    private sealed class LayerTargetCommandProbeNode(Rect bounds, Action<EffectiveScale> observe) : RenderNode
    {
        public override void Process(RenderNodeContext context)
        {
            RenderFragmentHandle layer = context.Layer(context.Inputs, bounds);
            TargetCommandDescription command = TargetCommandDescription.CreateRequestLocal(
                session =>
                {
                    observe(session.Inputs.Single().Placement.Scale);
                    session.Canvas.Use(static _ => { });
                },
                TargetRegion.Region(bounds),
                bounds,
                RenderHitTestContract.None
            );
            context.Publish(context.TargetCommand([layer], command));
        }
    }

    private sealed class DirectShaderRenderNode(ShaderDescription? description = null) : RenderNode
    {
        private static readonly ShaderDescription s_shader = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }"
        );

        private readonly ShaderDescription _description = description ?? s_shader;

        public override void Process(RenderNodeContext context)
        {
            foreach (RenderFragmentHandle input in context.Inputs)
                context.Publish(context.Shader(input, _description));
        }
    }

    private sealed class MaterializedSourceRenderNode(
        RenderTarget source,
        Rect bounds,
        EffectiveScale scale,
        Vector deviceGridOffset = default
    ) : RenderNode
    {
        public override void Process(RenderNodeContext context)
        {
            RenderResource<RenderTarget> target = context.Borrow(source);
            context.Publish(
                context.MaterializedInput(
                    MaterializedInputDescription.FromRenderTarget(
                        target,
                        new RenderPlacement(
                            bounds,
                            scale,
                            PixelRect.FromRect(bounds.Translate(deviceGridOffset), scale.Value),
                            deviceGridOffset
                        ),
                        RenderHitTestContract.OutputBounds
                    )
                )
            );
        }
    }

    private sealed class MutableScaleFusionNode : RenderNode
    {
        private static readonly RenderResourceSlot<Brush.Resource> s_fillSlot = new();
        private readonly Rect _bounds;
        private readonly PreserveWorkingScaleRenderNode _preserve;
        private readonly ConstantWorkingScaleRenderNode _fixed;
        private float _density;

        public MutableScaleFusionNode(Rect bounds, float density)
        {
            _bounds = bounds;
            _density = density;
            _preserve = new PreserveWorkingScaleRenderNode(
                CreateIdentityShaderEffect().ToResource(CompositionContext.Default)
            );
            _fixed = new ConstantWorkingScaleRenderNode(
                CreateIdentityShaderEffect().ToResource(CompositionContext.Default),
                1
            );
        }

        public void UpdateDensity(float density)
        {
            _density = density;
            MarkChanged();
        }

        public override void Process(RenderNodeContext context)
        {
            Brush.Resource fill = Brushes.Resource.White;
            RenderResource<Brush.Resource> fillToken = context.Borrow(fill);
            float density = _density;
            OpaqueRenderDescription description = OpaqueRenderDescription.Create(
                (Bounds: _bounds, Density: density),
                static (session, state) => session.UseResource(s_fillSlot, currentFill =>
                    {
                        using OpaqueRenderOutput output = session.CreateOutput(state.Bounds);
                        output.Canvas.Use(canvas => canvas.DrawRectangle(state.Bounds, currentFill, null));
                        session.Publish(output);
                    }),
                OpaqueRenderBoundsContract.Source(_bounds),
                RenderHitTestContract.None,
                RenderValueCardinality.Single,
                RenderScaleContract.Custom(new ScaleRecordingTestHelper.FixedScaleResolver(density).Resolve),
                resources: [s_fillSlot.Bind(fillToken)]
            );
            RenderFragmentHandle current = context.OpaqueSource(description);
            current = context.RecordNode(_preserve, [current]).Single();
            current = context.RecordNode(_fixed, [current]).Single();
            context.Publish(current);
        }

        protected override void OnDispose(bool disposing)
        {
            _fixed.Dispose();
            _preserve.Dispose();
            base.OnDispose(disposing);
        }
    }

    private sealed class DivergentScaleFanOutNode : RenderNode
    {
        private readonly VectorSourceNode _source;

        public DivergentScaleFanOutNode(Rect bounds, ICollection<float> observedWorkingScales)
        {
            _source = new VectorSourceNode(bounds, observedWorkingScales);
        }

        public override void Process(RenderNodeContext context)
        {
            RenderFragmentHandle shared = context.RecordNode(_source, []).Single();
            context.Publish(context.OpaqueMap(shared, CreateConsumer(1)));
            context.Publish(context.OpaqueMap(shared, CreateConsumer(2)));
        }

        protected override void OnDispose(bool disposing)
        {
            _source.Dispose();
            base.OnDispose(disposing);
        }

        private static OpaqueRenderDescription CreateConsumer(float scale) =>
            OpaqueRenderDescription.CreateRequestLocal(
                execute: static session =>
                {
                    using OpaqueRenderOutput output = session.CreateOutput(session.OutputBounds);
                    output.Canvas.Use(session.Inputs.Single().Draw);
                    session.Publish(output);
                },
                bounds: OpaqueRenderBoundsContract.Map(RenderBoundsContract.Identity),
                hitTest: RenderHitTestContract.AnyInput,
                valueCardinality: RenderValueCardinality.Single,
                scale: RenderScaleContract.Custom(new ScaleRecordingTestHelper.FixedScaleResolver(scale).Resolve)
            );

        private sealed class VectorSourceNode(Rect bounds, ICollection<float> observedWorkingScales) : RenderNode
        {
            public override void Process(RenderNodeContext context)
            {
                OpaqueRenderDescription source = OpaqueRenderDescription.CreateRequestLocal(
                    session =>
                    {
                        observedWorkingScales.Add(session.OutputPlacement.Scale.Value);
                        using OpaqueRenderOutput output = session.CreateOutput(bounds);
                        output.Canvas.Use(static canvas => canvas.Clear());
                        session.Publish(output);
                    },
                    OpaqueRenderBoundsContract.Source(bounds),
                    RenderHitTestContract.None,
                    RenderValueCardinality.Single,
                    RenderScaleContract.Vector
                );
                context.Publish(context.OpaqueSource(source));
            }
        }
    }

    private static float ThrowWorkingScaleResolver(ResolverCallLog log, RenderScaleContext _)
    {
        log.Record();
        throw new InvalidOperationException("The no-op resolver must remain lazy.");
    }

    private static void RecordAndShrinkEffectItemTargets(int _, CustomFilterEffectContext context)
    {
        s_effectItemCustomWorkingScale = context.WorkingScale;
        for (int index = 0; index < context.Targets.Count; index++)
        {
            EffectTarget current = context.Targets[index];
            EffectTarget replacement = context.CreateTarget(current.Bounds.WithWidth(100));
            using (ImmediateCanvas canvas = context.Open(replacement))
                canvas.Clear();
            current.Dispose();
            context.Targets[index] = replacement;
        }
    }

    private static float ObserveBranchWorkingScale(
        List<ScaleResolverObservation> observations,
        RenderScaleContext context
    )
    {
        observations.Add(new ScaleResolverObservation(context.InputSupplies.ToArray(), context.OutputBounds));
        EffectiveScale supply = context.InputSupplies.Single();
        return supply.IsUnbounded ? context.OutputScale : supply.Value;
    }

    private readonly record struct ShaderContextObservation(
        Rect InputBounds,
        Rect OutputBounds,
        Rect RequiredRegion,
        PixelRect DeviceBounds,
        EffectiveScale InputEffectiveScale,
        float OutputScale,
        float WorkingScale,
        float MaxWorkingScale
    )
    {
        public static ShaderContextObservation Capture(ShaderExecutionContext context) =>
            new(
                context.InputBounds,
                context.OutputBounds,
                context.RequiredRegion,
                context.OutputPlacement.DeviceBounds,
                context.InputEffectiveScale,
                context.OutputScale,
                context.OutputPlacement.Scale.Value,
                context.MaxWorkingScale
            );
    }

    private readonly record struct ScaleResolverObservation(
        IReadOnlyList<EffectiveScale> InputSupplies,
        Rect OutputBounds
    );

    private readonly record struct TargetCommandSourceIdentity(Rect Bounds, bool OwningTargetDomain);

    private sealed class OversampleMosaicRenderNode(FilterEffect.Resource effect) : FilterEffectRenderNode(effect)
    {
        private static readonly RenderScaleContract s_scale = RenderScaleContract.Custom(static metadata =>
            MathF.Min(
                MathF.Max(
                    RenderScaleUtilities.ResolveWorkingScale(
                        metadata.InputSupplies.ToArray(),
                        metadata.OutputScale,
                        metadata.MaxWorkingScale
                    ),
                    2 * metadata.OutputScale
                ),
                metadata.MaxWorkingScale
            )
        );

        protected override RenderScaleContract? GetWorkingScaleContract() => s_scale;
    }

    [Test]
    public void OversampleMosaicRenderNode_RunsRealEffect_AboveSupply_AtTwiceOutputScale()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var mosaic = new MosaicEffect();
            mosaic.TileSize.Value = new Size(10, 10);
            using var pipeline = ScaleRecordingTestHelper.Pipeline(
                ScaleRecordingTestHelper.Source(EffectiveScale.At(1)),
                new OversampleMosaicRenderNode(mosaic.ToResource(CompositionContext.Default))
            );
            using var renderer = new RenderNodeRenderer(
                pipeline,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                }
            );

            RenderNodeMeasurement measurement = renderer.Measure();
            Assert.That(
                measurement.HasFragments,
                Is.True,
                "the oversample escape hatch dropped its fragment — the effect did not apply"
            );
            Assert.That(
                measurement.EffectiveScale.Value,
                Is.EqualTo(2).Within(1e-4),
                "the oversample hatch must run the effect at w = 2 * s_out"
            );
            Assert.That(
                measurement.EffectiveScale.IsUnbounded,
                Is.False,
                "an oversampled effect buffer must be concrete At(w), not Unbounded"
            );

            using RenderTarget target = RenderTarget.Create(120, 90)!;
            using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 1))
            {
                canvas.Clear(Colors.Black);
                renderer.Render(canvas);
            }

            using Bitmap snapshot = target.Snapshot();
            using RenderTarget blackTarget = RenderTarget.Create(120, 90)!;
            using (var blackCanvas = new ImmediateCanvas(blackTarget, RenderIntent.Preview))
                blackCanvas.Clear(Colors.Black);
            using Bitmap black = blackTarget.Snapshot();
            Assert.That(
                ImageMetrics.MeanAbsoluteError(snapshot, black),
                Is.GreaterThan(0.01),
                "the oversampled effect produced an all-black buffer (it silently failed to draw)"
            );
        });
    }

    [Test]
    public void Push_RoutesThroughOverriddenCreateRenderNode_AndCustomWorkingScaleApplies()
    {
        var effect = new ClampToOutputEffect();
        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var container = new ContainerRenderNode();
        using var context = new GraphicsContext2D(container, new Size(120, 90), outputScale: 1);

        using (resource.Push(context)) { }

        Assert.That(container.Children, Has.Count.EqualTo(1), "Push added no render node");
        Assert.That(
            container.Children[0],
            Is.TypeOf<ClampToOutputEscapeHatchNode>(),
            "Push bypassed the overridden CreateRenderNode() escape hatch"
        );

        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            container.Children[0],
            EffectiveScale.At(2)
        );
        Assert.That(measurement.HasFragments, Is.True);
        Assert.That(
            measurement.EffectiveScale.Value,
            Is.EqualTo(1).Within(1e-4),
            "the overridden render node's clamp-to-output working scale did not drive the pipeline end-to-end"
        );
    }
}

[SuppressResourceClassGeneration]
internal sealed partial class ClampToOutputEffect : FilterEffect
{
    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = false;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        public Resource() { }

        public override FilterEffectRenderNode CreateRenderNode() => new ClampToOutputEscapeHatchNode(this);

        protected override void ApplyTo(FilterEffectContext context)
        {
            context.Brightness(0.75f);
        }
    }
}

internal sealed class ClampToOutputEscapeHatchNode(FilterEffect.Resource effect) : FilterEffectRenderNode(effect)
{
    private static readonly RenderScaleContract s_scale = RenderScaleContract.Custom(static metadata =>
        MathF.Min(
            RenderScaleUtilities.ResolveWorkingScale(
                metadata.InputSupplies.ToArray(),
                metadata.OutputScale,
                metadata.MaxWorkingScale
            ),
            metadata.OutputScale
        )
    );

    protected override RenderScaleContract? GetWorkingScaleContract() => s_scale;
}

[SuppressResourceClassGeneration]
internal sealed partial class WorkingScaleProbeEffect(Action<FilterEffectContext> apply) : FilterEffect
{
    private void ApplyEffect(FilterEffectContext context) => apply(context);

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = false;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        public Resource() { }

        protected override void ApplyTo(FilterEffectContext context) =>
            ((WorkingScaleProbeEffect)RequireOriginal()).ApplyEffect(context);
    }
}

internal static class ScaleRecordingTestHelper
{
    private static readonly Rect s_defaultBounds = new(0, 0, 120, 90);

    public static RenderNode Source(
        EffectiveScale scale,
        Rect? bounds = null,
        Action<OpaqueRenderSession>? observe = null
    ) => new FixedScaleSourceRenderNode(bounds ?? s_defaultBounds, scale, observe);

    public static RenderNode Materialize() => new MaterializeInputsRenderNode();

    public static RenderNode Layer(Rect domain) => new FiniteLayerInputsRenderNode(domain);

    public static RecordingPipelineRenderNode Pipeline(params RenderNode[] stages) => new(stages);

    public static RenderNode MultiInputPipeline(RenderNode[] sources, RenderNode stage) =>
        new MultiInputRecordingPipelineRenderNode(sources, stage);

    public static RecordingSubtreePipelineRenderNode SubtreePipeline(RenderNode subtree, params RenderNode[] stages) =>
        new(subtree, stages);

    public static RenderNodeMeasurement MeasureThrough(
        RenderNode node,
        EffectiveScale sourceScale,
        float outputScale = 1,
        float maxWorkingScale = float.PositiveInfinity
    )
    {
        using var pipeline = Pipeline(Source(sourceScale), node);
        return Measure(pipeline, outputScale, maxWorkingScale);
    }

    public static RenderNodeMeasurement Measure(
        RenderNode root,
        float outputScale = 1,
        float maxWorkingScale = float.PositiveInfinity,
        Rect? targetDomain = null
    )
    {
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                OutputScale = outputScale,
                MaxWorkingScale = maxWorkingScale,
                TargetDomain = targetDomain,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            }
        );
        return renderer.Measure();
    }

    internal sealed class RecordingPipelineRenderNode(params RenderNode[] stages) : RenderNode
    {
        private readonly RenderNode[] _stages = stages;

        public override void Process(RenderNodeContext context)
        {
            IReadOnlyList<RenderFragmentHandle> inputs = [];
            foreach (RenderNode stage in _stages)
                inputs = context.RecordNode(stage, inputs);

            context.PublishRange(inputs);
        }

        protected override void OnDispose(bool disposing)
        {
            foreach (RenderNode stage in _stages)
                stage.Dispose();
        }
    }

    internal sealed class RecordingSubtreePipelineRenderNode(RenderNode subtree, params RenderNode[] stages)
        : RenderNode
    {
        private readonly RenderNode _subtree = subtree;
        private readonly RenderNode[] _stages = stages;

        public override void Process(RenderNodeContext context)
        {
            IReadOnlyList<RenderFragmentHandle> inputs = context.RecordSubtree(_subtree);
            foreach (RenderNode stage in _stages)
                inputs = context.RecordNode(stage, inputs);

            context.PublishRange(inputs);
        }

        protected override void OnDispose(bool disposing)
        {
            _subtree.Dispose();
            foreach (RenderNode stage in _stages)
                stage.Dispose();
        }
    }

    private sealed class MultiInputRecordingPipelineRenderNode(RenderNode[] sources, RenderNode stage) : RenderNode
    {
        public override void Process(RenderNodeContext context)
        {
            RenderFragmentHandle[] inputs = sources.SelectMany(source => context.RecordNode(source, [])).ToArray();
            context.PublishRange(context.RecordNode(stage, inputs));
        }

        protected override void OnDispose(bool disposing)
        {
            stage.Dispose();
            foreach (RenderNode source in sources)
                source.Dispose();
            base.OnDispose(disposing);
        }
    }

    private sealed class FixedScaleSourceRenderNode(
        Rect bounds,
        EffectiveScale scale,
        Action<OpaqueRenderSession>? observe
    ) : RenderNode
    {
        private static readonly RenderResourceSlot<Brush.Resource> s_fillSlot = new();
        private static readonly RenderResourceSlot<SessionProbe<OpaqueRenderSession>> s_probeSlot = new();
        private readonly SessionProbe<OpaqueRenderSession> _probe = new(observe);

        public override void Process(RenderNodeContext context)
        {
            Brush.Resource fill = Brushes.Resource.White;
            RenderResource<Brush.Resource> fillToken = context.Borrow(fill);
            RenderResource<SessionProbe<OpaqueRenderSession>> probeToken = context.Borrow(_probe);
            RenderScaleContract scaleContract = scale.IsUnbounded
                ? RenderScaleContract.Vector
                : RenderScaleContract.Custom(new FixedScaleResolver(scale.Value).Resolve);
            context.Publish(
                context.OpaqueSource(
                    OpaqueRenderDescription.Create(
                        bounds,
                        static (session, currentBounds) =>
                            session.UseResource(s_probeSlot, probe =>
                                session.UseResource(s_fillSlot, currentFill =>
                                {
                                    probe.Observe(session);
                                    using OpaqueRenderOutput output = session.CreateOutput(currentBounds);
                                    output.Canvas.Use(canvas => canvas.DrawRectangle(currentBounds, currentFill, null));
                                    session.Publish(output);
                                })
                            ),
                        OpaqueRenderBoundsContract.Source(bounds),
                        RenderHitTestContract.None,
                        RenderValueCardinality.Single,
                        scaleContract,
                        resources: [s_fillSlot.Bind(fillToken), s_probeSlot.Bind(probeToken)]
                    )
                )
            );
        }
    }

    private sealed class MaterializeInputsRenderNode : RenderNode
    {
        public override void Process(RenderNodeContext context)
        {
            foreach (RenderFragmentHandle input in context.Inputs)
            {
                OpaqueRenderDescription description = OpaqueRenderDescription.CreateRequestLocal(
                    execute: static session =>
                    {
                        using OpaqueRenderOutput output = session.CreateOutput(session.OutputBounds);
                        output.Canvas.Use(session.Inputs[0].Draw);
                        session.Publish(output);
                    },
                    bounds: OpaqueRenderBoundsContract.Map(RenderBoundsContract.Identity),
                    hitTest: RenderHitTestContract.AnyInput,
                    valueCardinality: RenderValueCardinality.Single,
                    scale: RenderScaleContract.MaterializeAtWorkingScale
                );
                context.Publish(context.OpaqueMap(input, description));
            }
        }
    }

    private sealed class FiniteLayerInputsRenderNode(Rect domain) : RenderNode
    {
        public override void Process(RenderNodeContext context) =>
            context.Publish(context.Layer(context.Inputs, domain));
    }

    internal sealed record FixedScaleResolver(float Value)
    {
        public float Resolve(RenderScaleContext _) => Value;
    }
}
