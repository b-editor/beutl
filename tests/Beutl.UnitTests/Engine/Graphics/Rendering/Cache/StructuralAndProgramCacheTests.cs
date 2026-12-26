using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

[TestFixture]
public sealed class StructuralAndProgramCacheTests
{
    private const string FirstSource = "uniform float gain; half4 apply(half4 color) { return color * gain; }";
    private const string SecondSource =
        "uniform float gain; half4 apply(half4 color) { return half4(color.rgb * gain, color.a); }";

    [Test]
    public void ShortLivedRenderersShareCompiledEffectsAndKeepTheirCurrentUniforms()
    {
        using var source = new CpuRenderTarget(8, 8);
        source.Value.Canvas.Clear(new SKColor(160, 96, 32, 224));
        using Bitmap reference = source.Snapshot();
        foreach (float gain in new[] { 0.25f, 0.75f, 0.5f })
        {
            using var node = new ExecutableParameterShaderNode(source) { Value = gain };
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Delivery,
                    TargetDomain = new Rect(0, 0, 8, 8),
                    CacheOptions = RenderCacheOptions.Disabled,
                },
                new CpuRenderTargetFactory()
            );
            long misses = renderer.ProgramCacheStatistics.Misses;
            using RenderNodeRasterization result = renderer.Rasterize();
            Assert.That(
                MaximumScaledDifference(reference, result.Bitmap!.GetPixelSpan<ushort>().ToArray(), gain),
                Is.LessThan(0.002)
            );
            if (gain != 0.25f)
            {
                Assert.That(renderer.LastExecutionStatistics.ProgramCacheHits, Is.GreaterThan(0));
                Assert.That(renderer.ProgramCacheStatistics.Misses, Is.EqualTo(misses));
            }
        }
    }

    [Test]
    public void ParameterOnlyAnimation_ReusesOneStructuralPlanForOneHundredFrames()
    {
        using var source = new CpuRenderTarget(8, 8);
        source.Value.Canvas.Clear(new SKColor(160, 96, 32, 224));
        using Bitmap sourceBitmap = source.Snapshot();
        using var node = new ExecutableParameterShaderNode(source);
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(0, 0, 8, 8),
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            },
            new CpuRenderTargetFactory(),
            RenderProgramCaches.Create()
        );
        ushort[]? firstPixels = null;
        ushort[]? finalPixels = null;

        for (int frame = 0; frame < 100; frame++)
        {
            node.Value = frame / 100f;
            using RenderNodeRasterization raster = renderer.Rasterize();
            Assert.That(raster.Bitmap, Is.Not.Null);
            if (frame == 0)
                firstPixels = raster.Bitmap!.GetPixelSpan<ushort>().ToArray();
            if (frame == 99)
                finalPixels = raster.Bitmap!.GetPixelSpan<ushort>().ToArray();
        }

        StructuralPlanCacheStatistics statistics = renderer.StructuralPlanCacheStatistics;
        double maximumFinalDifference = MaximumScaledDifference(sourceBitmap, finalPixels!, 0.99f);
        Assert.Multiple(() =>
        {
            Assert.That(statistics.Compilations, Is.EqualTo(1));
            Assert.That(statistics.Misses, Is.EqualTo(1));
            Assert.That(statistics.Hits, Is.EqualTo(99));
            Assert.That(statistics.Replacements, Is.Zero);
            Assert.That(renderer.ProgramCacheStatistics.Creations, Is.EqualTo(1));
            Assert.That(renderer.ProgramCacheStatistics.Misses, Is.EqualTo(1));
            Assert.That(renderer.ProgramCacheStatistics.Hits, Is.EqualTo(99));
            Assert.That(renderer.LastExecutionStatistics.ProgramCacheHits, Is.EqualTo(1));
            Assert.That(
                finalPixels,
                Is.Not.EqualTo(firstPixels),
                "a warmed plan and program must bind the current frame's direct uniform value"
            );
            Assert.That(finalPixels, Has.Some.Not.Zero, "the final animated frame must produce a non-vacuous result");
            Assert.That(
                maximumFinalDifference,
                Is.LessThan(0.002),
                "the final warmed frame must bind the authored 0.99 direct-uniform value"
            );
        });
    }

    private static double MaximumScaledDifference(Bitmap source, ushort[] actual, float scale)
    {
        ReadOnlySpan<ushort> expected = source.GetPixelSpan<ushort>();
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        double maximum = 0;
        for (int index = 0; index < actual.Length; index++)
        {
            float sourceValue = (float)BitConverter.UInt16BitsToHalf(expected[index]);
            float actualValue = (float)BitConverter.UInt16BitsToHalf(actual[index]);
            maximum = Math.Max(maximum, Math.Abs(actualValue - (sourceValue * scale)));
        }

        return maximum;
    }

    [Test]
    public void BoundsOnlyRuntimeChange_ReusesPlanAndResolvesCurrentBounds()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode { Bounds = new Rect(1, 2, 8, 6) };

        using CompiledRenderRequest first = Compile(cache, node);
        ExecutionIslandPlan firstPlan = first.ExecutionPlan;
        CompiledShaderRun run = firstPlan.ShaderRuns.Single();
        RenderFragmentReference firstOutput = run.GetOutput(first.Graph);
        Assert.That(firstOutput.Bounds, Is.EqualTo(node.Bounds));

        node.Bounds = new Rect(4, 3, 17, 11);
        using CompiledRenderRequest second = Compile(cache, node);
        RenderFragmentReference secondOutput = run.GetOutput(second.Graph);

        Assert.Multiple(() =>
        {
            Assert.That(second.ExecutionPlan, Is.SameAs(firstPlan));
            Assert.That(secondOutput, Is.Not.SameAs(firstOutput));
            Assert.That(secondOutput.Bounds, Is.EqualTo(node.Bounds));
            Assert.That(second.SelectedOutputBounds, Is.EqualTo(node.Bounds));
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void DeclaredStructuralToggle_CompilesExactlyOneReplacement()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode();

        using (Compile(cache, node)) { }

        node.StructuralVariant = 1;
        using (Compile(cache, node)) { }
        using (Compile(cache, node)) { }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void FusionMode_IsPartOfStructuralIdentity()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode();

        using (Compile(cache, node, FusionMode.Enabled)) { }
        using (Compile(cache, node, FusionMode.Disabled)) { }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
        });
    }

    [Test]
    public void OpacityBoundsEligibilityChange_ReplacesStructuralPlan()
    {
        var inputBounds = new Rect(2, 3, 12, 8);
        AssertOpacityEligibilityChangeReplacesStructuralPlan(
            inputBounds,
            new Rect(2, 3, 11, 8),
            EffectiveScale.Unbounded,
            EffectiveScale.Unbounded
        );
    }

    [Test]
    public void OpacityScaleEligibilityChange_ReplacesStructuralPlan()
    {
        var bounds = new Rect(2, 3, 12, 8);
        AssertOpacityEligibilityChangeReplacesStructuralPlan(
            bounds,
            bounds,
            EffectiveScale.Unbounded,
            EffectiveScale.At(1)
        );
    }

    [Test]
    public void StructuralIdentityMatch_AgreesWithEqualityForEachGraphChange()
    {
        var bounds = new Rect(2, 3, 12, 8);
        Rect moved = bounds.Translate(new Vector(5, 1));
        using RenderRequest request = CreateRequest(FusionMode.Enabled);
        using RenderRequest other = CreateRequest(FusionMode.Enabled);
        using RenderRequest unfused = CreateRequest(FusionMode.Disabled);
        var resolution = new RenderCacheResolution([]);
        var limited = new SkslBackendBudget(new object(), 2, 16, 4, 4096, 1024);
        StructuralPlanIdentity identity = StructuralPlanIdentity.Create(
            request.Options.PlanIdentity,
            CreateOpacityGraph(request.Id, bounds, bounds, EffectiveScale.Unbounded, EffectiveScale.Unbounded),
            SkslBackendBudget.Unlimited,
            resolution
        );
        (
            string Change,
            RenderRequest Request,
            Rect Input,
            Rect Opacity,
            EffectiveScale Scale,
            SkslBackendBudget Budget,
            bool Same
        )[] cases =
        [
            (
                "nothing, in another request",
                other,
                bounds,
                bounds,
                EffectiveScale.Unbounded,
                SkslBackendBudget.Unlimited,
                true
            ),
            (
                "bounds that keep the merge",
                other,
                moved,
                moved,
                EffectiveScale.Unbounded,
                SkslBackendBudget.Unlimited,
                true
            ),
            (
                "bounds that end the merge",
                other,
                bounds,
                new Rect(2, 3, 11, 8),
                EffectiveScale.Unbounded,
                SkslBackendBudget.Unlimited,
                false
            ),
            (
                "a scale that ends the merge",
                other,
                bounds,
                bounds,
                EffectiveScale.At(1),
                SkslBackendBudget.Unlimited,
                false
            ),
            ("the fusion mode", unfused, bounds, bounds, EffectiveScale.Unbounded, SkslBackendBudget.Unlimited, false),
            ("the shader budget", other, bounds, bounds, EffectiveScale.Unbounded, limited, false),
        ];

        Assert.Multiple(() =>
        {
            foreach (var change in cases)
            {
                RecordedRenderGraph graph = CreateOpacityGraph(
                    change.Request.Id,
                    change.Input,
                    change.Opacity,
                    EffectiveScale.Unbounded,
                    change.Scale
                );
                RenderRequestPlanIdentity plan = change.Request.Options.PlanIdentity;
                bool equal = identity.Equals(StructuralPlanIdentity.Create(plan, graph, change.Budget, resolution));
                Assert.That(equal, Is.EqualTo(change.Same), $"Equals after {change.Change}");
                Assert.That(
                    identity.Matches(plan, graph, change.Budget, resolution),
                    Is.EqualTo(equal),
                    $"Matches after {change.Change}"
                );
            }
        });
    }

    [Test]
    public void AStructuralPlanHit_AllocatesNoIdentity()
    {
        var bounds = new Rect(2, 3, 12, 8);
        using var cache = new StructuralPlanCache();
        using RenderRequest request = CreateRequest(FusionMode.Enabled);
        RecordedRenderGraph graph = CreateOpacityGraph(
            request.Id,
            bounds,
            bounds,
            EffectiveScale.Unbounded,
            EffectiveScale.Unbounded
        );
        var resolution = new RenderCacheResolution([]);
        ExecutionIslandPlan compiled = GetOrCompileMatching(cache, request, graph, resolution);
        _ = GetOrCompileMatching(cache, request, graph, resolution);

        long before = GC.GetAllocatedBytesForCurrentThread();
        ExecutionIslandPlan reused = GetOrCompileMatching(cache, request, graph, resolution);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Multiple(() =>
        {
            Assert.That(reused, Is.SameAs(compiled));
            Assert.That(allocated, Is.Zero);
            Assert.That(cache.Statistics.Hits, Is.EqualTo(2));
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(1));
        });
    }

    [Test]
    public void Renderer_PersistsStructuralCacheAcrossRequests()
    {
        using var node = new EmptyNode();
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest { Intent = RenderIntent.Preview }
        );

        using (renderer.Rasterize()) { }
        using (renderer.Rasterize()) { }

        Assert.Multiple(() =>
        {
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
            Assert.That(renderer.StructuralPlanCacheStatistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void RenderInputReadbackSelection_ReplacesStructuralPlanAndRebindsSnapshots()
    {
        using var node = new MutableTargetCommandReadbackNode();
        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(0, 0, 8, 8),
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            },
            new CpuRenderTargetFactory()
        );

        using (renderer.Rasterize()) { }

        node.ReadFirstInput = false;
        using (renderer.Rasterize()) { }

        Assert.Multiple(() =>
        {
            Assert.That(node.SnapshotCounts, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Misses, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Replacements, Is.EqualTo(1));
            Assert.That(renderer.StructuralPlanCacheStatistics.Hits, Is.Zero);
        });
    }

    [Test]
    public void NestedRequestFamily_ReusesEveryCurrentPlanAndTrimsRemovedMembers()
    {
        using var cache = new StructuralPlanCache();
        using var child = new EmptyNode();
        using var nested = new NestedParentNode(child);
        using var flat = new EmptyNode();

        using (Compile(cache, nested)) { }
        using (Compile(cache, nested)) { }

        StructuralPlanCacheStatistics warmed = cache.Statistics;
        Assert.Multiple(() =>
        {
            Assert.That(warmed.Compilations, Is.EqualTo(2));
            Assert.That(warmed.Misses, Is.EqualTo(2));
            Assert.That(warmed.Hits, Is.EqualTo(2));
            Assert.That(warmed.Replacements, Is.Zero);
            Assert.That(warmed.RetainedPlans, Is.EqualTo(2));
        });

        using (Compile(cache, flat)) { }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Hits, Is.EqualTo(3));
            Assert.That(cache.Statistics.RetainedPlans, Is.EqualTo(1));
        });
    }

    [Test]
    public void NestedChildStructuralChange_ReplacesOnlyChildPlanAndReusesParentPlan()
    {
        using var cache = new StructuralPlanCache();
        using var child = new ParameterShaderNode();
        using var parent = new NestedParentNode(child);

        using (Compile(cache, parent)) { }

        child.StructuralVariant = 1;

        using (Compile(cache, parent)) { }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(3));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(3));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
            Assert.That(cache.Statistics.RetainedPlans, Is.EqualTo(2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NestedRequestAddedOrRemoved_ReusesUnchangedAncestorPlans(bool initiallyIncluded)
    {
        using var cache = new StructuralPlanCache();
        using var leaf = new ParameterShaderNode();
        using var child = new OptionalNestedParentNode(leaf) { IncludeChild = initiallyIncluded };
        using var parent = new NestedParentNode(child);
        using var root = new NestedParentNode(parent);
        using CompiledRenderRequest first = Compile(cache, root);
        StructuralPlanCacheStatistics before = cache.Statistics;

        child.IncludeChild = !initiallyIncluded;
        using CompiledRenderRequest second = Compile(cache, root);

        Assert.Multiple(() =>
        {
            Assert.That(second.ExecutionPlan, Is.SameAs(first.ExecutionPlan));
            Assert.That(
                second.NestedRequests.Single().ExecutionPlan,
                Is.SameAs(first.NestedRequests.Single().ExecutionPlan)
            );
            Assert.That(
                second.NestedRequests.Single().NestedRequests.Single().ExecutionPlan,
                Is.SameAs(first.NestedRequests.Single().NestedRequests.Single().ExecutionPlan)
            );
            Assert.That(cache.Statistics.Hits - before.Hits, Is.EqualTo(3));
            Assert.That(cache.Statistics.Compilations - before.Compilations, Is.EqualTo(initiallyIncluded ? 0 : 1));
            Assert.That(cache.Statistics.Replacements, Is.Zero);
            Assert.That(cache.Statistics.RetainedPlans, Is.EqualTo(initiallyIncluded ? 3 : 4));
            Assert.That(
                second.NestedRequests.Single().NestedRequests.Single().NestedRequests,
                Has.Length.EqualTo(initiallyIncluded ? 0 : 1)
            );
        });
    }

    [Test]
    public void TargetLayerScope_EmptyRegionClass_CompilesOneReplacement()
    {
        using var cache = new StructuralPlanCache();
        using var node = new MutableTargetLayerScopeNode();

        using (Compile(cache, node)) { }

        node.Region = TargetRegion.Region(new Rect(0, 0, 8, 8));
        using (Compile(cache, node)) { }
        using (Compile(cache, node)) { }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
        });
    }

    private static ExecutionIslandPlan GetOrCompile(
        StructuralPlanCache cache,
        StructuralPlanIdentity identity,
        RecordedRenderGraph graph
    )
    {
        return cache.GetOrCompile(identity, graph, static graph =>
            new ExecutionIslandPlanner().Plan(
                graph,
                RenderRequestCompiler.ResolveRoots(graph),
                new RenderCacheResolution([]),
                FusionMode.Enabled,
                SkslBackendBudget.Unlimited
            )
        );
    }

    private static ExecutionIslandPlan GetOrCompileMatching(
        StructuralPlanCache cache,
        RenderRequest request,
        RecordedRenderGraph graph,
        RenderCacheResolution resolution
    ) =>
        cache.GetOrCompile(
            request.Options.PlanIdentity,
            graph,
            SkslBackendBudget.Unlimited,
            resolution,
            (Graph: graph, Resolution: resolution),
            static state =>
                new ExecutionIslandPlanner().Plan(
                    state.Graph,
                    RenderRequestCompiler.ResolveRoots(state.Graph),
                    state.Resolution,
                    FusionMode.Enabled,
                    SkslBackendBudget.Unlimited
                )
        );

    private static void AssertOpacityEligibilityChangeReplacesStructuralPlan(
        Rect changedInputBounds,
        Rect changedOpacityBounds,
        EffectiveScale changedInputScale,
        EffectiveScale changedOpacityScale
    )
    {
        var eligibleBounds = new Rect(2, 3, 12, 8);
        using var cache = new StructuralPlanCache();
        using RenderRequest eligibleRequest = CreateRequest(FusionMode.Enabled);
        using RenderRequest changedRequest = CreateRequest(FusionMode.Enabled);
        RecordedRenderGraph eligibleGraph = CreateOpacityGraph(
            eligibleRequest.Id,
            eligibleBounds,
            eligibleBounds,
            EffectiveScale.Unbounded,
            EffectiveScale.Unbounded
        );
        RecordedRenderGraph changedGraph = CreateOpacityGraph(
            changedRequest.Id,
            changedInputBounds,
            changedOpacityBounds,
            changedInputScale,
            changedOpacityScale
        );
        StructuralPlanIdentity eligibleIdentity = StructuralPlanIdentity.Create(
            eligibleRequest.Options.PlanIdentity,
            eligibleGraph,
            SkslBackendBudget.Unlimited,
            new RenderCacheResolution([])
        );
        StructuralPlanIdentity changedIdentity = StructuralPlanIdentity.Create(
            changedRequest.Options.PlanIdentity,
            changedGraph,
            SkslBackendBudget.Unlimited,
            new RenderCacheResolution([])
        );
        _ = GetOrCompile(cache, eligibleIdentity, eligibleGraph);
        _ = GetOrCompile(cache, changedIdentity, changedGraph);

        Assert.Multiple(() =>
        {
            Assert.That(eligibleIdentity, Is.Not.EqualTo(changedIdentity));
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.Zero);
        });
    }

    private static RecordedRenderGraph CreateOpacityGraph(
        RenderRequestId requestId,
        Rect inputBounds,
        Rect opacityBounds,
        EffectiveScale inputScale,
        EffectiveScale opacityScale
    )
    {
        var input = new RenderFragmentReference(
            RenderFragmentKind.ContributeValues,
            inputBounds,
            inputScale,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [],
            payload: null,
            RenderFragmentHitTest.Bounds
        );
        var opacity = new RenderFragmentReference(
            RenderFragmentKind.Opacity,
            opacityBounds,
            opacityScale,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [input],
            new OpacityRenderFragmentPayload(0.625f, OpacityRenderNode.CreateFusionDescription(0.625f)),
            RenderFragmentHitTest.Bounds
        );
        var builder = new RecordedRenderGraphBuilder(requestId);
        foreach (RenderFragmentReference reference in new[] { input, opacity })
            builder.AddFragment(reference);

        builder.PublishRoot(opacity.Id!.Value);
        return builder.Build();
    }

    private static CompiledRenderRequest Compile(
        StructuralPlanCache cache,
        RenderNode node,
        FusionMode fusionMode = FusionMode.Enabled
    )
    {
        RenderRequest request = CreateRequest(fusionMode);
        try
        {
            RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(node);
            return new RenderRequestCompiler(cache).Compile(request, graph);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private static RenderRequest CreateRequest(FusionMode fusionMode) =>
        new(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Auxiliary,
                outputScale: 1,
                maxWorkingScale: 1,
                cachePolicy: RenderCacheOptions.Disabled,
                fusionMode: fusionMode
            )
        );

    // Each setter raises HasChanges because its value reaches the recording.
    private sealed class ParameterShaderNode : RenderNode
    {
        private Rect _bounds = new(2, 3, 12, 8);
        private float _value = 0.25f;
        private int _structuralVariant;

        public Rect Bounds
        {
            get => _bounds;
            set => SetRecordedField(ref _bounds, value);
        }

        public float Value
        {
            get => _value;
            set => SetRecordedField(ref _value, value);
        }

        public int StructuralVariant
        {
            get => _structuralVariant;
            set => SetRecordedField(ref _structuralVariant, value);
        }

        private void SetRecordedField<T>(ref T field, T value)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;

            field = value;
            MarkChanged();
        }

        public override void Process(RenderNodeContext context)
        {
            OpaqueRenderDescription source = OpaqueRenderDescription.Create(
                ("source-frame", Value),
                static (_, _) => { },
                OpaqueRenderBoundsContract.Source(Bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale
            );
            RenderFragmentHandle input = context.OpaqueSource(source);
            string shaderSource = StructuralVariant == 0 ? FirstSource : SecondSource;
            ShaderDescription description = ShaderDescription.CurrentPixel(shaderSource, bindings =>
                bindings.Uniform("gain", Value)
            );
            context.Publish(context.Shader(input, description));
        }
    }

    private sealed class EmptyNode : RenderNode
    {
        public override void Process(RenderNodeContext context) { }
    }

    private sealed class NestedParentNode(RenderNode child) : RenderNode
    {
        public override void Process(RenderNodeContext context) =>
            _ = context.RecordNestedTargetAtScale(child, new Rect(0, 0, 8, 8), 1);
    }

    private sealed class OptionalNestedParentNode(RenderNode child) : RenderNode
    {
        private bool _includeChild;

        public bool IncludeChild
        {
            get => _includeChild;
            set
            {
                if (_includeChild == value)
                    return;
                _includeChild = value;
                MarkChanged();
            }
        }

        public override void Process(RenderNodeContext context)
        {
            if (IncludeChild)
                _ = context.RecordNestedTargetAtScale(child, new Rect(0, 0, 8, 8), 1);
        }
    }

    private sealed class MutableTargetLayerScopeNode : RenderNode
    {
        private TargetRegion _region = TargetRegion.Empty;

        public TargetRegion Region
        {
            get => _region;
            set
            {
                if (_region.Equals(value))
                    return;

                _region = value;
                MarkChanged();
            }
        }

        public override void Process(RenderNodeContext context) =>
            context.Publish(context.TargetLayerScope([], Region));
    }

    private sealed class MutableTargetCommandReadbackNode : RenderNode
    {
        private static readonly Rect s_bounds = new(0, 0, 8, 8);
        private bool _readFirstInput = true;

        public bool ReadFirstInput
        {
            get => _readFirstInput;
            set
            {
                if (_readFirstInput == value)
                    return;

                _readFirstInput = value;
                MarkChanged();
            }
        }

        public int[] SnapshotCounts { get; } = new int[2];

        public override void Process(RenderNodeContext context)
        {
            RenderFragmentHandle first = context.OpaqueSource(CreateSource());
            RenderFragmentHandle second = context.OpaqueSource(CreateSource());
            int selectedInput = ReadFirstInput ? 0 : 1;
            RenderFragmentHandle command = context.TargetCommand(
                [first, second],
                TargetCommandDescription.CreateRequestLocal(
                    session => session.Inputs[selectedInput].UseSnapshot(_ => SnapshotCounts[selectedInput]++),
                    TargetRegion.Empty,
                    Rect.Empty,
                    RenderHitTestContract.None,
                    inputReadbacks: ReadFirstInput
                        ? [RenderInputReadback.All, RenderInputReadback.None]
                        : [RenderInputReadback.None, RenderInputReadback.All]
                )
            );
            context.PublishRange([first, second, command]);
        }

        private static OpaqueRenderDescription CreateSource() =>
            OpaqueRenderDescription.CreateRequestLocal(
                session =>
                {
                    using OpaqueRenderOutput output = session.CreateOutput(session.OutputBounds);
                    session.Publish(output);
                },
                OpaqueRenderBoundsContract.Source(s_bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale
            );
    }

    private sealed class ExecutableParameterShaderNode(RenderTarget source) : RenderNode
    {
        private float _value;

        public float Value
        {
            get => _value;
            set
            {
                if (_value.Equals(value))
                    return;

                _value = value;
                MarkChanged();
            }
        }

        public override void Process(RenderNodeContext context)
        {
            RenderResource<RenderTarget> target = context.Borrow(source);
            RenderFragmentHandle input = context.MaterializedInput(
                MaterializedInputDescription.FromRenderTarget(
                    target,
                    new RenderPlacement(new Rect(0, 0, 8, 8), EffectiveScale.At(1), new PixelRect(0, 0, 8, 8), default),
                    RenderHitTestContract.OutputBounds
                )
            );
            ShaderDescription shader = ShaderDescription.CurrentPixel(FirstSource, bindings =>
                bindings.Uniform("gain", Value)
            );
            context.Publish(context.Shader(input, shader));
        }
    }
}
