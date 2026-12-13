using System.Collections.Immutable;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

[TestFixture]
public sealed class RenderCacheResolutionTests
{
    private static readonly Rect s_bounds = new(0, 0, 64, 64);
    private static readonly RenderCacheResolutionContext s_context = new(
        RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
        new RenderCacheDeviceContextIdentity("device-a", "context-a"));

    [TestCase(false)]
    [TestCase(true)]
    public void LayerDoesNotCacheAnOptedOutDescendant(bool completeTarget)
    {
        var child = new SolidCacheNode(disableCache: true);
        using var layer = new LayerRenderNode(s_bounds);
        layer.AddChild(child);
        layer.Cache.RecordStableRequests();
        using var target = new CompleteTargetRenderNode(layer, []);
        using var renderer = CreateFrameRenderer(completeTarget ? target : layer);
        for (int i = 0; i < 8; i++)
        {
            using var raster = renderer.Rasterize();
        }
        Assert.That(child.ExecuteCount, Is.EqualTo(8), "An ancestor cache must not suppress execution of an opted-out child.");
    }

    [Test]
    public void RendererDoesNotCacheAnOptedOutDescendant()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            SolidCacheNode? child = null;
            var drawable = new OptOutNodeDrawable(() => child = new SolidCacheNode(disableCache: true));
            using var resource = drawable.ToResource(CompositionContext.Default);
            using var renderer = new Renderer(64, 64, RenderIntent.Preview)
            {
                CacheOptions = RenderCacheOptions.Enabled,
            };
            var frame = new CompositionFrame(
                [resource],
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(64, 64),
                null);

            for (int i = 0; i < 8; i++)
            {
                renderer.Render(frame);
            }

            Assert.That(child, Is.Not.Null);
            Assert.That(child!.ExecuteCount, Is.EqualTo(8), "Renderer must not cache an ancestor above an opted-out child.");
        });
    }

    [Test]
    public void Recorder_DeclaresOnlyWarmEnabledNodeCandidatesWithoutReadingCachePixels()
    {
        using var coldNode = new CacheableNode(disableCache: false);
        using var warmNode = new CacheableNode(disableCache: false);
        using var disabledNode = new CacheableNode(disableCache: true);
        warmNode.Cache.RecordStableRequests();
        disabledNode.Cache.RecordStableRequests();

        using var coldRequest = NewRequest();
        using var firstWarmRequest = NewRequest();
        using var secondWarmRequest = NewRequest();
        using var disabledRequest = NewRequest();
        RecordedRenderGraph cold = new RenderRequestRecorder(coldRequest).Record(coldNode);
        RecordedRenderGraph firstWarm = new RenderRequestRecorder(firstWarmRequest).Record(warmNode);
        RecordedRenderGraph secondWarm = new RenderRequestRecorder(secondWarmRequest).Record(warmNode);
        RecordedRenderGraph disabled = new RenderRequestRecorder(disabledRequest).Record(disabledNode);

        Assert.Multiple(() =>
        {
            Assert.That(cold.CacheCandidates, Is.Empty);
            Assert.That(disabled.CacheCandidates, Is.Empty);
            Assert.That(firstWarm.CacheCandidates.Length, Is.EqualTo(1));
            Assert.That(firstWarm.CacheCandidates.Single().Cache, Is.SameAs(warmNode.Cache));
            Assert.That(
                secondWarm.CacheCandidates.Single().CacheKey,
                Is.SameAs(firstWarm.CacheCandidates.Single().CacheKey));
            Assert.That(warmNode.ExecuteCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void Recorder_OffersOneCandidatePerNodeEvenWhenTwoParentsShareIt()
    {
        var shared = new CacheableNode(disableCache: false);
        shared.Cache.RecordStableRequests();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new ReferencesChildRenderNode(shared));

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.That(
            graph.CacheCandidates.Count(candidate => ReferenceEquals(candidate.Cache, shared.Cache)),
            Is.EqualTo(1),
            "A shared node must offer its cache one candidate, not one per parent.");
    }

    [Test]
    public void Recorder_PreparesASharedNodeOncePerRequestAndStillRecordsEachOccurrence()
    {
        var shared = new PreparationCountingNode();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new ReferencesChildRenderNode(shared));

        using var first = NewRequest();
        using var second = NewRequest();
        RecordedRenderGraph firstGraph = new RenderRequestRecorder(first).Record(container);
        RecordedRenderGraph secondGraph = new RenderRequestRecorder(second).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(
                shared.PrepareCount,
                Is.EqualTo(2),
                "PrepareForRequest runs once per request however many parents reach the node.");
            Assert.That(
                new[] { firstGraph.PublicationRoots.Length, secondGraph.PublicationRoots.Length },
                Is.All.EqualTo(2),
                "each parent still publishes the occurrence it recorded, so one call did not merge them.");
        });
    }

    // The recorder takes its node sets from a per-thread pool. A recording that failed part-way must hand them
    // back empty, or the next request would skip preparing every node the failed one had reached.
    [Test]
    public void Recorder_PreparesEveryNodeAgainAfterARecordingThatFailed()
    {
        var prepared = new PreparationCountingNode();
        var failing = new FailsWhileSetNode { Fail = true };
        using var container = new ContainerRenderNode();
        container.AddChild(prepared);
        container.AddChild(failing);

        using (RenderRequest failedRequest = NewRequest())
        {
            Assert.That(
                () => new RenderRequestRecorder(failedRequest).Record(container),
                Throws.InvalidOperationException.With.Message.EqualTo(FailsWhileSetNode.Message));
        }

        failing.Fail = false;
        using RenderRequest request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(prepared.PrepareCount, Is.EqualTo(2), "Each request prepares the node again.");
            Assert.That(graph.PublicationRoots, Has.Length.EqualTo(2));
        });
    }

    [Test]
    public void Recorder_PreparesANodeReachedWithExplicitInputsOncePerRequest()
    {
        var shared = new PreparationCountingNode();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new RecordsWithExplicitInputsNode(shared));

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(shared.PrepareCount, Is.EqualTo(1));
            Assert.That(graph.PublicationRoots.Length, Is.EqualTo(2));
        });
    }

    [Test]
    public void Recorder_KeepsSiblingsCacheableAfterOneOfThemOptsOut()
    {
        var disabledNode = new CacheableNode(disableCache: true);
        var laterNode = new CacheableNode(disableCache: false);
        disabledNode.Cache.RecordStableRequests();
        laterNode.Cache.RecordStableRequests();
        using var container = new ContainerRenderNode();
        container.AddChild(disabledNode);
        container.AddChild(laterNode);

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.That(
            graph.CacheCandidates.Select(static candidate => candidate.Cache),
            Is.EqualTo(new[] { laterNode.Cache }),
            "A container hierarchy is recorded onto one parent checkpoint, so a node opting out of the "
            + "cache must not decide for the siblings recorded after it.");
    }

    [Test]
    public void FrameCache_ColdMissPublishesAndWarmHitSkipsProducerWithPixelParity()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = CreateFrameRenderer(node);

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization warm = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(cold.Bitmap, Is.Not.Null);
            Assert.That(warm.Bitmap, Is.Not.Null);
            Assert.That(node.ExecuteCount, Is.EqualTo(1));
            Assert.That(node.Cache.IsCached, Is.True);
            Assert.That(
                warm.Bitmap!.GetPixelSpan<ushort>().SequenceEqual(cold.Bitmap!.GetPixelSpan<ushort>()),
                Is.True);
        });
    }

    [Test]
    public void StaticPrefixCache_AcceptsHundredAnimatedFramesWithZeroPrefixExecution()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = CreateFrameRenderer(node);

        using RenderNodeRasterization first = renderer.Rasterize();
        Assert.That(node.ExecuteCount, Is.EqualTo(1),
            "the static prefix must execute exactly once on the cold frame");
        ushort[] firstPixels = first.Bitmap!.GetPixelSpan<ushort>().ToArray();

        for (int frame = 1; frame < 100; frame++)
        {
            using RenderNodeRasterization rasterization = renderer.Rasterize();
            Assert.That(
                rasterization.Bitmap!.GetPixelSpan<ushort>().SequenceEqual(firstPixels),
                Is.True,
                $"warm frame {frame} must match the cold prefix output");
        }

        Assert.Multiple(() =>
        {
            Assert.That(node.ExecuteCount, Is.EqualTo(1),
                "the static prefix must not re-execute across 100 animated frames");
            Assert.That(node.Cache.IsCached, Is.True);
        });
    }

    [Test]
    public void ExecutionFailure_RejectsEveryStagedCaptureWithoutPartialPublication()
    {
        using var root = new ContainerRenderNode();
        var completed = new SolidCacheNode();
        var failing = new SolidCacheNode(throwOnExecute: true);
        completed.Cache.RecordStableRequests();
        failing.Cache.RecordStableRequests();
        root.AddChild(completed);
        root.AddChild(failing);
        using var renderer = CreateFrameRenderer(root);

        Assert.That(() => renderer.Rasterize(), Throws.InvalidOperationException);
        Assert.Multiple(() =>
        {
            Assert.That(completed.ExecuteCount, Is.EqualTo(1));
            Assert.That(failing.ExecuteCount, Is.EqualTo(1));
            Assert.That(completed.Cache.IsCached, Is.False);
            Assert.That(failing.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void PublicationFailure_RejectsTheWholeBatch()
    {
        using var root = new ContainerRenderNode();
        var first = new SolidCacheNode();
        var invalidatedOwner = new SolidCacheNode();
        invalidatedOwner.OnExecute = invalidatedOwner.Cache.Dispose;
        first.Cache.RecordStableRequests();
        invalidatedOwner.Cache.RecordStableRequests();
        root.AddChild(first);
        root.AddChild(invalidatedOwner);
        using var renderer = CreateFrameRenderer(root);

        Assert.That(() => renderer.Rasterize(), Throws.InstanceOf<ObjectDisposedException>());
        Assert.Multiple(() =>
        {
            Assert.That(first.Cache.IsCached, Is.False);
            Assert.That(invalidatedOwner.Cache.IsCached, Is.False);
        });
    }


    [Test]
    public void AuxiliaryRequests_MayNotPublishPersistentMisses()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_bounds,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
        });

        using (renderer.Rasterize())
        using (renderer.Rasterize())
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(node.ExecuteCount, Is.EqualTo(2));
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void ParentHit_SupersedesChildWithoutLookingUpOrRewritingIt()
    {
        RenderFragmentReference child = Pure();
        RenderFragmentReference parent = Pure([child]);
        using Scenario scenario = Build(
            [child, parent],
            [parent],
            [(child, "child"), (parent, "parent")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        lookup.AddRange(GetMissCaptures(cold));

        RenderCacheResolution warmed = Resolve(scenario, lookup);
        RenderCacheDecision childDecision = GetDecision(warmed, scenario.Candidate(child));
        RenderCacheDecision parentDecision = GetDecision(warmed, scenario.Candidate(parent));

        Assert.Multiple(() =>
        {
            Assert.That(parentDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(childDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Superseded));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "parent" }));
            Assert.That(parent.Inputs.Single(), Is.SameAs(child));
            Assert.That(scenario.Graph.Fragments.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public void ParentMiss_LeavesValidChildHitSelectableAndStagesTheParent()
    {
        RenderFragmentReference child = Pure();
        RenderFragmentReference parent = Pure([child], payload: new RuntimeValue(1));
        using Scenario scenario = Build(
            [child, parent],
            [parent],
            [(child, "child"), (parent, "parent")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetDecision(cold, scenario.Candidate(child)));

        RenderCacheResolution warmed = Resolve(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(warmed, scenario.Candidate(parent)).Kind,
                Is.EqualTo(RenderCacheResolutionKind.MissCapture));
            Assert.That(
                GetDecision(warmed, scenario.Candidate(child)).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(GetHits(warmed).Single().Candidate.FragmentId, Is.EqualTo(child.Id));
            Assert.That(GetMissCaptures(warmed).Single().Candidate.FragmentId, Is.EqualTo(parent.Id));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "parent", "child" }));
        });
    }

    [Test]
    public void SelectedIndex_PreservesHitAndEveryMissForTheSameProducer()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        RenderFragmentReference third = Pure();
        using Scenario scenario = Build(
            [first, second, third],
            [first, second, third],
            [(first, "first"), (second, "second"), (third, "third")]);
        RenderCacheResolution cold = Resolve(scenario);
        RenderCacheCandidate producer = cold.Decisions[0].Candidate;
        RenderCacheCandidate secondCandidate = cold.Decisions[1].Candidate with
        {
            FragmentId = producer.FragmentId,
        };
        RenderCacheCandidate thirdCandidate = cold.Decisions[2].Candidate with
        {
            FragmentId = producer.FragmentId,
        };
        RenderOutputCacheIdentity hitIdentity = cold.Decisions[0].Identity!;
        var hitEntry = new RenderCacheEntry(hitIdentity, new object());
        var resolution = new RenderCacheResolution(
        [
            new RenderCacheDecision(
                producer,
                RenderCacheResolutionKind.Hit,
                null,
                hitEntry),
            cold.Decisions[1] with { Candidate = secondCandidate },
            cold.Decisions[2] with { Candidate = thirdCandidate },
        ]);

        int[] missDecisionIndices = resolution
            .GetMissCaptureDecisionIndices(producer.FragmentId)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(resolution.Decisions.Select(static decision => decision.Candidate.Id.Value),
                Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.EqualTo(2));
            Assert.That(resolution.TryGetHit(producer.FragmentId, out RenderCacheDecision hit), Is.True);
            Assert.That(hit.HitEntry, Is.SameAs(hitEntry));
            Assert.That(missDecisionIndices, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(
                GetDecision(resolution, thirdCandidate.Id).Candidate,
                Is.SameAs(thirdCandidate));
        });
    }

    [TestCase("TargetCommand")]
    [TestCase("RawTargetScope")]
    [TestCase("TargetCapture")]
    public void TargetAndRawCandidates_BypassWhilePureChildrenRemainSelectable(
        string boundaryKindName)
    {
        RenderFragmentKind boundaryKind = Enum.Parse<RenderFragmentKind>(boundaryKindName);
        RenderFragmentReference child = Pure();
        RenderFragmentReference boundary = Boundary(boundaryKind, child);
        RenderFragmentReference[] roots = boundaryKind == RenderFragmentKind.TargetCapture
            ? [child, boundary]
            : [boundary];
        using Scenario scenario = Build(
            [child, boundary],
            roots,
            [(child, "child"), (boundary, "boundary")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        RenderCacheDecision coldChildDecision = GetDecision(cold, scenario.Candidate(child));
        Assert.That(coldChildDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.MissCapture));
        lookup.Add(coldChildDecision);

        RenderCacheResolution warmed = Resolve(scenario, lookup);
        RenderCacheDecision boundaryDecision = GetDecision(warmed, scenario.Candidate(boundary));
        RenderCacheDecision childDecision = GetDecision(warmed, scenario.Candidate(child));

        Assert.Multiple(() =>
        {
            Assert.That(boundaryDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(childDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
        });
    }

    [Test]
    public void CompleteIdentity_InvalidatesCoverageDensityFormatPurposeDeviceContextAndBounds()
    {
        using Scenario baseline = SingleCandidate();
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        AssertMiss(SingleCandidate(requestedRegion: new Rect(0, 0, 32, 64)), s_context, lookup);
        AssertMiss(SingleCandidate(outputScale: 2), s_context, lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                new RenderCacheFormatIdentity("RGBA8", "Premultiplied", "LinearSrgb"),
                s_context.DeviceContext),
            lookup);
        AssertMiss(SingleCandidate(purpose: RenderRequestPurpose.Auxiliary), s_context, lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                s_context.Format,
                new RenderCacheDeviceContextIdentity("device-b", "context-a")),
            lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                s_context.Format,
                new RenderCacheDeviceContextIdentity("device-a", "context-b")),
            lookup);
        AssertMiss(SingleCandidate(bounds: new Rect(0, 0, 63, 64)), s_context, lookup);
    }

    [Test]
    public void BinderFreeShaderIdentity_ReusesAcrossUnobservedSharedStageRequirement()
    {
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        using Scenario baseline = ShaderFanOut(description, widenSiblingRequirement: false);
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        using Scenario expanded = ShaderFanOut(description, widenSiblingRequirement: true);
        RenderCacheResolution resolution = Resolve(expanded, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("shared")),
                Is.Not.EqualTo(baseline.Regions.GetFragmentRequirement(baseline.Named("shared"))));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.Zero);
        });
    }

    [Test]
    public void BinderFreeCandidateIdentity_ReusesWhenExternalReusableSiblingChangesSharedRequirement()
    {
        using Scenario baseline = ExternalReusableShaderFanOut(widenSiblingRequirement: false);
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        using Scenario expanded = ExternalReusableShaderFanOut(widenSiblingRequirement: true);
        RenderCacheResolution resolution = Resolve(expanded, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("candidate")),
                Is.EqualTo(baseline.Regions.GetFragmentRequirement(baseline.Named("candidate"))));
            Assert.That(
                baseline.Regions.GetFragmentRequirement(baseline.Named("producer")),
                Is.EqualTo(RequiredRegion.Region(new Rect(16, 16, 16, 16))));
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("producer")),
                Is.EqualTo(RequiredRegion.Region(new Rect(8, 8, 32, 32))));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.Zero);
        });
    }

    [Test]
    public void GridSensitiveIdentity_DistinguishesIntegralDestinationTranslations()
    {
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        var firstContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            deviceGridOffset: new Vector(1, 1));
        var secondContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            deviceGridOffset: new Vector(2, 2));
        var lookup = new RecordingLookup();
        using (Scenario first = ShaderCandidate(description))
        {
            RenderCacheResolution cold = Resolve(first, context: firstContext);
            lookup.AddRange(GetMissCaptures(cold));
        }

        using Scenario second = ShaderCandidate(description);
        RenderCacheResolution moved = Resolve(second, lookup, secondContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(moved), Is.Empty);
            Assert.That(moved.MissCaptureCount, Is.EqualTo(1));
        });
    }

    [TestCase(2f, 2f)]
    [TestCase(1.5f, 1.5f)]
    public void DivergentFanOut_ColdAndWarmCacheUseHighestCappedDensity(
        float maxWorkingScale,
        float expectedDensity)
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference unitScale = FixedScaleMap(source, 1, 1);
        RenderFragmentReference doubleScale = FixedScaleMap(source, 2, expectedDensity);
        using Scenario scenario = Build(
            [source, unitScale, doubleScale],
            [unitScale, doubleScale],
            [(source, "source")],
            maxWorkingScale: maxWorkingScale);

        RenderCacheResolution cold = Resolve(scenario);
        RenderCacheDecision capture = GetMissCaptures(cold).Single();
        var lookup = new RecordingLookup();
        lookup.Add(capture);

        RenderCacheResolution warm = Resolve(scenario, lookup);
        RenderCacheDecision decision = GetDecision(warm, scenario.Candidate(source));

        Assert.Multiple(() =>
        {
            Assert.That(capture.Identity!.Density, Is.EqualTo(expectedDensity));
            Assert.That(decision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(decision.HitEntry!.Identity.Density, Is.EqualTo(expectedDensity));
        });
    }

    [Test]
    public void MaterializationDemands_OpacityMaskDependencyUsesActiveTargetDensity()
    {
        RenderFragmentReference primary = Pure(scale: EffectiveScale.At(0.5f));
        RenderFragmentReference maskDependency = Pure();
        var opacityMask = new RenderFragmentReference(
            RenderFragmentKind.OpacityMask,
            s_bounds,
            EffectiveScale.At(0.5f),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [primary, maskDependency],
            payload: null,
            RenderFragmentHitTest.Bounds);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [opacityMask],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[opacityMask], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[primary], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[maskDependency], Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void MaterializationDemands_CachedOpacityMaskDependencyUsesValueDensity()
    {
        RenderFragmentReference primary = Pure(scale: EffectiveScale.At(0.5f));
        RenderFragmentReference maskDependency = Pure();
        var opacityMask = new RenderFragmentReference(
            RenderFragmentKind.OpacityMask,
            s_bounds,
            EffectiveScale.At(0.5f),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [primary, maskDependency],
            payload: null,
            RenderFragmentHitTest.Bounds);
        var boundaries = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance)
        {
            opacityMask,
        };

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [opacityMask],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                boundaries).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[opacityMask], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[primary], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[maskDependency], Is.EqualTo(EffectiveScale.At(0.5f)));
        });
    }




    [Test]
    public void OpacityMaskIdentity_IncludesUnboundedDependencyMaterializationDemand()
    {
        using Scenario unitScale = OpacityMaskCandidate(outputScale: 1);
        using Scenario doubleScale = OpacityMaskCandidate(outputScale: 2);
        ImmutableArray<RenderFragmentReference> unitRoots =
            RenderRequestCompiler.ResolveRoots(unitScale.Graph);
        ImmutableArray<RenderFragmentReference> doubleRoots =
            RenderRequestCompiler.ResolveRoots(doubleScale.Graph);
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> unitDemands =
            RenderMaterializationDemandResolver.Resolve(
                unitRoots,
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty,
                unitScale.Graph).Demands;
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> doubleDemands =
            RenderMaterializationDemandResolver.Resolve(
                doubleRoots,
                outputScale: 2,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty,
                doubleScale.Graph).Demands;

        RenderFragmentOutputIdentity unitIdentity = RenderFragmentOutputIdentity.Create(
            unitRoots.Single(),
            unitScale.Graph.RequestId,
            unitDemands);
        RenderFragmentOutputIdentity doubleIdentity = RenderFragmentOutputIdentity.Create(
            doubleRoots.Single(),
            doubleScale.Graph.RequestId,
            doubleDemands);

        Assert.Multiple(() =>
        {
            Assert.That(
                unitDemands[unitScale.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
            Assert.That(
                doubleDemands[doubleScale.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(doubleIdentity, Is.Not.EqualTo(unitIdentity));
        });
    }

    [Test]
    public void SingleCandidate_ColdAndWarmConvergeWithinTwoPassesAndProbeLookupOnce()
    {
        using Scenario scenario = SingleCandidate();
        var lookup = new RecordingLookup();

        RenderCachePlanningResult cold = ResolvePlanning(scenario, lookup);
        Assert.Multiple(() =>
        {
            Assert.That(cold.Resolution.MissCaptureCount, Is.EqualTo(1));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });

        lookup.Add(GetMissCaptures(cold.Resolution).Single());
        lookup.RequestedKeys.Clear();
        RenderCachePlanningResult warm = ResolvePlanning(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(warm.Resolution), Has.Length.EqualTo(1));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });
    }

    [Test]
    public void LookupOnlyStableHit_ConvergesInTwoPassesWithOneUnderlyingProbe()
    {
        using Scenario scenario = SingleCandidate();
        RenderCachePlanningResult cold = ResolvePlanning(scenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold.Resolution).Single());
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(result.Resolution), Has.Length.EqualTo(1));
            Assert.That(result.Resolution.MissCaptureCount, Is.Zero);
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });
    }

    [Test]
    public void FourPassBoundaryCascade_FallsBackWithUncachedDemandsAndReportsTheCap()
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference fourth = ValueReplayMap(
            source,
            EffectiveScale.At(0.0625f),
            "fourth-runtime");
        RenderFragmentReference third = ValueReplayMap(
            fourth,
            EffectiveScale.At(0.125f),
            "third-runtime");
        RenderFragmentReference second = ValueReplayMap(
            third,
            EffectiveScale.At(0.25f),
            "second-runtime");
        RenderFragmentReference first = ValueReplayMap(
            second,
            EffectiveScale.At(0.5f),
            "first-runtime");
        using Scenario scenario = Build(
            [source, fourth, third, second, first],
            [first],
            [
                (fourth, "fourth"),
                (third, "third"),
                (second, "second"),
                (first, "first"),
            ],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["source"] = source,
            });
        var lookup = new DelayedIdentityHitLookup(
            new Dictionary<object, int>
            {
                ["first"] = 1,
                ["second"] = 2,
                ["third"] = 3,
                ["fourth"] = 4,
            });
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(
                result.Resolution.Decisions,
                Has.All.Property(nameof(RenderCacheDecision.Kind))
                    .EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("source")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void OpacityMaskCacheBoundary_ColdAndWarmCrossDensityUseStableValueDemand()
    {
        using Scenario coldScenario = OpacityMaskCandidate(outputScale: 1);
        RenderCachePlanningResult cold = ResolvePlanning(coldScenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold.Resolution).Single());

        using Scenario warmScenario = OpacityMaskCandidate(outputScale: 2);
        RenderCachePlanningResult warm = ResolvePlanning(warmScenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                cold.MaterializationDemands[coldScenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(
                warm.MaterializationDemands[warmScenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(GetHits(warm.Resolution), Has.Length.EqualTo(1));
            Assert.That(
                GetHits(warm.Resolution).Single().Identity,
                Is.EqualTo(GetMissCaptures(cold.Resolution).Single().Identity));
        });
    }

    [Test]
    public void LookupOnlyBoundaryCycle_FallsBackToUncachedReplayDemands()
    {
        using Scenario scenario = OpacityMaskCandidate(outputScale: 1);
        var lookup = new FirstIdentityOnlyLookup();
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(result.Resolution), Is.Empty);
            Assert.That(result.Resolution.MissCaptureCount, Is.Zero);
            Assert.That(
                result.Resolution.Decisions.Single().Kind,
                Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void NestedValueReplayCaches_WarmParentHitUsesRawPlanningBoundaries()
    {
        RenderFragmentReference dependency = Pure();
        RenderFragmentReference child = ValueReplayMap(dependency, EffectiveScale.At(1), "child");
        RenderFragmentReference parent = ValueReplayMap(child, EffectiveScale.At(0.5f), "parent");
        using Scenario scenario = Build(
            [dependency, child, parent],
            [parent],
            [(child, "child"), (parent, "parent")],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["dependency"] = dependency,
                ["child"] = child,
                ["parent"] = parent,
            });
        RenderCachePlanningResult cold = ResolvePlanning(scenario);
        var lookup = new RecordingLookup();
        lookup.AddRange(GetMissCaptures(cold.Resolution));

        RenderCachePlanningResult warm = ResolvePlanning(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(warm.Resolution, scenario.Candidate("parent")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(
                GetDecision(warm.Resolution, scenario.Candidate("child")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Superseded));
            Assert.That(
                warm.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void PlanningBoundaryThatBecomesIneligible_IsRemovedFromFinalDemands()
    {
        var expandedBounds = new Rect(0, 0, 12_000, 1);
        var parentBounds = new Rect(0, 0, 32, 32);
        RenderFragmentReference dependency = Pure();
        RenderBoundsContract expandChild = RenderBoundsContract.Create(
            static _ => new Rect(0, 0, 12_000, 1),
            static _ => s_bounds);
        RenderFragmentReference child = ValueReplayMap(
            dependency,
            EffectiveScale.Unbounded,
            "expanding-child",
            expandedBounds,
            expandChild);
        RenderBoundsContract shrinkToParent = RenderBoundsContract.CreateFullInput(
            static _ => new Rect(0, 0, 32, 32));
        RenderFragmentReference parent = ValueReplayMap(
            child,
            EffectiveScale.At(2),
            "shrink-parent",
            parentBounds,
            shrinkToParent);
        using Scenario scenario = Build(
            [dependency, child, parent],
            [parent],
            [(child, "child"), (parent, "parent")],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["dependency"] = dependency,
                ["child"] = child,
                ["parent"] = parent,
            },
            cacheRules: new RenderCacheRules(MaxPixels: 20_000, MinPixels: 1));

        RenderCachePlanningResult result = ResolvePlanning(scenario);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(result.Resolution, scenario.Candidate("parent")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.MissCapture));
            Assert.That(
                GetDecision(result.Resolution, scenario.Candidate("child")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(2)));
        });
    }

    [Test]
    public void MaterializationDemands_TargetCommandLayerUsesConcreteInputSupply()
    {
        RenderFragmentReference denseInput = Pure(scale: EffectiveScale.At(2));
        var layer = new RenderFragmentReference(
            RenderFragmentKind.Layer,
            s_bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [denseInput],
            payload: null,
            RenderFragmentHitTest.Bounds);
        var command = new RenderFragmentReference(
            RenderFragmentKind.TargetCommand,
            s_bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.None,
            contributesValuesToTarget: false,
            canBeUsedAsValueInput: false,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [layer],
            payload: null,
            RenderFragmentHitTest.None);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [command],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[layer], Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(demands[denseInput], Is.EqualTo(EffectiveScale.At(2)));
        });
    }

    [Test]
    public void MaterializationDemands_AnInputLogicalScopeCarriesItsDeclaredDemandBackwards()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = AuthoredTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand),
            RenderScopeTransformSpace.InputLogical);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(4)));
    }

    [Test]
    public void MaterializationDemands_AnAmbientTargetScopeLeavesTheDemandAlone()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = AuthoredTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand),
            RenderScopeTransformSpace.AmbientTarget);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(1)));
    }

    [Test]
    public void MaterializationDemands_RawTargetScopeCarriesItsDeclaredDemandBackwards()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = RawTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(4)));
    }

    [Test]
    public void MaterializationDemands_RawTargetScopeWithoutABackwardMapLeavesTheDemandAlone()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = RawTargetScope(
            leaf,
            RenderScaleContract.MapInputSupplyPreservingDemand(ReduceSupplyByFour));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(1)));
    }

    [TestCase(4f)]
    [TestCase(float.PositiveInfinity)]
    public void MaterializationDemands_UpscalingTransformStaysWithinWorkingAndBufferCeilings(
        float maxWorkingScale)
    {
        var bounds = new Rect(0, 0, 8, 6);
        RenderFragmentReference leaf = Pure(bounds: bounds);
        var layer = new RenderFragmentReference(
            RenderFragmentKind.Layer,
            bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [leaf],
            new LayerRenderFragmentPayload(bounds),
            RenderFragmentHitTest.Bounds);
        RenderFragmentReference transform = ValueReplayMap(
            layer,
            EffectiveScale.Unbounded,
            "upscale",
            scaleContract: RenderScaleContract.MapInputSupply(
                static supply => supply,
                ScaleDemandByOneMillion));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [transform],
                outputScale: 1,
                maxWorkingScale: maxWorkingScale,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        float expected = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(
            bounds, MathF.Min(1_000_000, maxWorkingScale));
        PixelRect allocated = PixelRect.FromRect(bounds, demands[layer].Value);
        Assert.Multiple(() =>
        {
            Assert.That(demands[layer], Is.EqualTo(EffectiveScale.At(expected)));
            Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(expected)));
            Assert.That(allocated.Width, Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(allocated.Height, Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
        });
    }

    [Test]
    public void MaterializationDemands_PreviewDropEligibleTracksEffectOnlyConsumers()
    {
        RenderFragmentReference effectOnlySource = Pure();
        RenderFragmentReference sharedSource = Pure();
        RenderFragmentReference shaderForEffectOnly = Shader(
            effectOnlySource,
            ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
        RenderFragmentReference shaderForShared = Shader(
            sharedSource,
            ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
        RenderFragmentReference nonEffectConsumer = Pure([sharedSource]);

        RenderMaterializationDemandResolution resolution = ResolveSyntheticDemands(
            [shaderForEffectOnly, shaderForShared, nonEffectConsumer],
            outputScale: 1,
            maxWorkingScale: float.PositiveInfinity,
            cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(resolution.PreviewDropEligibleMaterializations, Does.Contain(effectOnlySource));
            Assert.That(resolution.PreviewDropEligibleMaterializations, Does.Not.Contain(sharedSource));
            Assert.That(resolution.PreviewDropEligibleMaterializations, Does.Not.Contain(shaderForEffectOnly));
            Assert.That(resolution.PreviewDropEligibleMaterializations, Does.Not.Contain(shaderForShared));
        });
    }

    private static RenderMaterializationDemandResolution ResolveSyntheticDemands(
        IReadOnlyList<RenderFragmentReference> roots,
        float outputScale,
        float maxWorkingScale,
        IReadOnlySet<RenderFragmentReference> cacheBoundaries)
    {
        var builder = new RecordedRenderGraphBuilder(new RenderRequestId(1));
        var visited = new HashSet<RenderFragmentReference>(ReferenceEqualityComparer.Instance);

        void Visit(RenderFragmentReference fragment)
        {
            if (!visited.Add(fragment))
                return;

            foreach (RenderFragmentReference input in fragment.Inputs)
                Visit(input);

            builder.AddFragment(fragment);
        }

        foreach (RenderFragmentReference root in roots)
        {
            Visit(root);
            builder.PublishRoot(root.Id!.Value);
        }

        return RenderMaterializationDemandResolver.Resolve(
            roots,
            outputScale,
            maxWorkingScale,
            cacheBoundaries,
            builder.Build());
    }

    [Test]
    public void ContributeValuesCache_DelegatesDensityAndFootprintToLargeLayerInput()
    {
        var inputBounds = new Rect(0, 0, 64, 1);
        var layerDomain = new Rect(0, 0, 10_000, 1);
        var requestedRegion = new Rect(0, 0, 1, 1);
        const float outputScale = 2;
        float expectedDensity = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(layerDomain, outputScale);
        RenderFragmentReference leaf = Pure(bounds: inputBounds);
        var layer = new RenderFragmentReference(
            RenderFragmentKind.Layer,
            inputBounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: false,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [leaf],
            new LayerRenderFragmentPayload(layerDomain),
            RenderFragmentHitTest.None);
        var contributing = new RenderFragmentReference(
            RenderFragmentKind.ContributeValues,
            inputBounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [layer],
            payload: null,
            RenderFragmentHitTest.Bounds);
        using Scenario scenario = Build(
            [leaf, layer, contributing],
            [contributing],
            [(contributing, "contributing")],
            requestedRegion,
            outputScale,
            cacheRules: new RenderCacheRules(MaxPixels: 1_000, MinPixels: 1));

        RenderCachePlanningResult planning = ResolvePlanning(scenario);
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            planning.MaterializationDemands;
        RenderCacheDecision decision = GetDecision(
            planning.Resolution,
            scenario.Candidate(contributing));

        Assert.Multiple(() =>
        {
            Assert.That(demands[contributing], Is.EqualTo(EffectiveScale.At(expectedDensity)));
            Assert.That(demands[layer], Is.EqualTo(EffectiveScale.At(expectedDensity)));
            Assert.That(
                (long)PixelRect.FromRect(layerDomain, expectedDensity).Width,
                Is.GreaterThan(1_000));
            Assert.That(decision.Kind, Is.EqualTo(RenderCacheResolutionKind.Bypass));
        });
    }

    [Test]
    public void FullHashCollision_NeverSubstitutesAnUnequalEntry()
    {
        using Scenario first = SingleCandidate(candidateKey: new CollidingKey("first"));
        RenderCacheResolution cold = Resolve(first);
        RenderCacheEntry wrong = new(GetMissCaptures(cold).Single().Identity!, new object());
        using Scenario second = SingleCandidate(candidateKey: new CollidingKey("second"));

        RenderCacheResolution resolution = Resolve(second, new CollisionLookup(wrong));

        Assert.Multiple(() =>
        {
            Assert.That(wrong.Identity.GetHashCode(),
                Is.EqualTo(GetMissCaptures(resolution).Single().Identity!.GetHashCode()));
            Assert.That(GetHits(resolution), Is.Empty);
            Assert.That(resolution.MissCaptureCount, Is.EqualTo(1));
            Assert.That(GetMissCaptures(resolution).Single().Identity, Is.Not.EqualTo(wrong.Identity));
        });
    }

    [Test]
    public void FusionMode_IsPartOfRenderOutputCacheIdentity()
    {
        var lookup = new RecordingLookup();
        RenderOutputCacheIdentity enabledIdentity;
        using (Scenario enabled = SingleCandidate(fusionMode: FusionMode.Enabled))
        {
            RenderCacheResolution cold = Resolve(enabled, lookup);
            RenderCacheDecision capture = GetMissCaptures(cold).Single();
            enabledIdentity = capture.Identity!;
            lookup.Add(capture);
        }

        using Scenario disabled = SingleCandidate(fusionMode: FusionMode.Disabled);
        RenderCacheResolution resolution = Resolve(disabled, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(resolution), Is.Empty);
            Assert.That(resolution.MissCaptureCount, Is.EqualTo(1));
            Assert.That(GetMissCaptures(resolution).Single().Identity, Is.Not.EqualTo(enabledIdentity));
        });
    }

    [Test]
    public void MissCapture_RetainsProducerIdentitySemanticDagAndTokenTopology()
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference command = Boundary(RenderFragmentKind.TargetCommand, source);
        using Scenario scenario = Build(
            [source, command],
            [command],
            [(source, "source")]);
        TargetDependencyPlan before = TargetDependencyLowerer.Lower([command], rootDomain: null);

        RenderCacheResolution resolution = Resolve(scenario);
        TargetDependencyPlan after = TargetDependencyLowerer.Lower([command], rootDomain: null);
        RenderCacheDecision capture = GetMissCaptures(resolution).Single();

        Assert.Multiple(() =>
        {
            Assert.That(capture.Candidate.FragmentId, Is.EqualTo(source.Id!.Value));
            Assert.That(capture.Identity, Is.SameAs(resolution.Decisions.Single().Identity));
            Assert.That(scenario.Graph.GetFragment(capture.Candidate.FragmentId), Is.SameAs(source));
            Assert.That(command.Inputs.Single(), Is.SameAs(source));
            Assert.That(after.Steps, Is.EqualTo(before.Steps));
            Assert.That(after.Scopes, Is.EqualTo(before.Scopes));
        });
    }

    [Test]
    public void CandidatesThatCanNeitherCaptureNorHit_AllBypassWithoutAFinalSweep()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        using Scenario scenario = Build(
            [first, second],
            [first, second],
            [(first, "first"), (second, "second")],
            cacheRules: RenderCacheRules.Create(maxPixels: 1, minPixels: 1));
        var resolver = new RenderCacheResolver();

        RenderCachePlanningResult planning = resolver.Resolve(
            scenario.Request,
            scenario.Graph,
            scenario.Regions,
            RenderRequestCompiler.ResolveRoots(scenario.Graph),
            s_context,
            lookup: null);

        Assert.Multiple(() =>
        {
            Assert.That(
                planning.Resolution.Decisions.Select(static decision => decision.Kind),
                Is.EqualTo(new[] { RenderCacheResolutionKind.Bypass, RenderCacheResolutionKind.Bypass }));
            Assert.That(
                planning.Resolution.Decisions.Select(static decision => decision.Candidate),
                Is.EqualTo(scenario.Graph.CacheCandidates));
            Assert.That(planning.MaterializationDemands.Keys, Is.EquivalentTo(new[] { first, second }));
            Assert.That(resolver.FinalResolutionCount, Is.Zero);
        });
    }

    [Test]
    public void CandidatesThatCanCapture_StillTakeTheFinalSweep()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        using Scenario scenario = Build(
            [first, second],
            [first, second],
            [(first, "first"), (second, "second")]);
        var resolver = new RenderCacheResolver();

        RenderCachePlanningResult planning = resolver.Resolve(
            scenario.Request,
            scenario.Graph,
            scenario.Regions,
            RenderRequestCompiler.ResolveRoots(scenario.Graph),
            s_context,
            lookup: null);

        Assert.Multiple(() =>
        {
            Assert.That(
                planning.Resolution.Decisions.Select(static decision => decision.Kind),
                Is.EqualTo(new[] { RenderCacheResolutionKind.MissCapture, RenderCacheResolutionKind.MissCapture }));
            Assert.That(resolver.FinalResolutionCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void LookupOnlyCandidatesThatMiss_AllBypassWithoutAFinalSweep()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        using Scenario scenario = Build(
            [first, second],
            [first, second],
            [(first, "first"), (second, "second")]);
        var lookupOnly = new RenderCacheResolutionContext(
            RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
            new RenderCacheDeviceContextIdentity("device-a", "context-a"),
            allowPersistentLookup: true,
            allowCapturePublication: false);
        var lookup = new RecordingLookup();
        var resolver = new RenderCacheResolver();

        RenderCachePlanningResult planning = resolver.Resolve(
            scenario.Request,
            scenario.Graph,
            scenario.Regions,
            RenderRequestCompiler.ResolveRoots(scenario.Graph),
            lookupOnly,
            lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                planning.Resolution.Decisions.Select(static decision => decision.Kind),
                Is.EqualTo(new[] { RenderCacheResolutionKind.Bypass, RenderCacheResolutionKind.Bypass }));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "first", "second" }));
            Assert.That(resolver.FinalResolutionCount, Is.Zero);
        });
    }

    [Test]
    public void LookupOnlyCandidatesThatHit_StillTakeTheFinalSweep()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        using Scenario scenario = Build(
            [first, second],
            [first, second],
            [(first, "first"), (second, "second")]);
        var lookupOnly = new RenderCacheResolutionContext(
            RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
            new RenderCacheDeviceContextIdentity("device-a", "context-a"),
            allowPersistentLookup: true,
            allowCapturePublication: false);
        var lookup = new RecordingLookup();
        lookup.AddRange(GetMissCaptures(Resolve(scenario)));
        var resolver = new RenderCacheResolver();

        RenderCachePlanningResult planning = resolver.Resolve(
            scenario.Request,
            scenario.Graph,
            scenario.Regions,
            RenderRequestCompiler.ResolveRoots(scenario.Graph),
            lookupOnly,
            lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                planning.Resolution.Decisions.Select(static decision => decision.Kind),
                Is.EqualTo(new[] { RenderCacheResolutionKind.Hit, RenderCacheResolutionKind.Hit }));
            Assert.That(resolver.FinalResolutionCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Resolve_BeforeRegionDiscovery_IsRejected()
    {
        RenderFragmentReference source = Pure();
        using Scenario scenario = Build(
            [source],
            [source],
            [(source, "source")],
            stopAtMetadata: true);

        Assert.That(
            () => new RenderCacheResolver().Resolve(
                scenario.Request,
                scenario.Graph,
                scenario.Regions,
                RenderRequestCompiler.ResolveRoots(scenario.Graph),
                s_context,
                lookup: null),
            Throws.InvalidOperationException);
    }

    private static Scenario ShaderCandidate(ShaderDescription description)
    {
        RenderFragmentReference source = Pure();
        var shader = new RenderFragmentReference(
            RenderFragmentKind.Shader,
            s_bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [source],
            new ShaderRenderFragmentPayload(description),
            RenderFragmentHitTest.Bounds);
        return Build(
            [source, shader],
            [shader],
            [(shader, "shader")]);
    }

    private static Scenario ShaderFanOut(
        ShaderDescription sharedDescription,
        bool widenSiblingRequirement)
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference shared = Shader(source, sharedDescription);
        RenderFragmentReference candidate = Shader(
            shared,
            ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
        RenderBoundsContract siblingBounds = widenSiblingRequirement
            ? RenderBoundsContract.Create(
                static input => input,
                static requested => requested.Inflate(new Thickness(8)))
            : RenderBoundsContract.Create(
                static input => input,
                static requested => requested);
        RenderFragmentReference sibling = Shader(
            shared,
            ShaderDescription.WholeSource(
                "uniform shader src; half4 main(float2 coord) { return src.eval(coord); }",
                siblingBounds));

        return Build(
            [source, shared, candidate, sibling],
            [candidate, sibling],
            [(candidate, "fanout-candidate")],
            requestedRegion: new Rect(16, 16, 16, 16),
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["candidate"] = candidate,
                ["shared"] = shared,
            });
    }

    private static Scenario ExternalReusableShaderFanOut(bool widenSiblingRequirement)
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference producer = Shader(
            source,
            ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
        RenderFragmentReference candidate = Shader(
            producer,
            ShaderDescription.CurrentPixel("half4 apply(half4 color) { return color; }"));
        RenderBoundsContract siblingBounds = widenSiblingRequirement
            ? RenderBoundsContract.Create(
                static input => input,
                static requested => requested.Inflate(new Thickness(8)))
            : RenderBoundsContract.Create(
                static input => input,
                static requested => requested);
        ShaderDescription siblingDescription = ShaderDescription.WholeSource(
            "uniform shader src; uniform float amount; "
            + "half4 main(float2 coord) { return src.eval(coord) * amount; }",
            siblingBounds,
            bindings => bindings.Uniform(
                "amount",
                1f,
                static (writer, value, context) => writer.Set(value + context.InputBounds.Width)));
        RenderFragmentReference sibling = Shader(producer, siblingDescription);

        return Build(
            [source, producer, candidate, sibling],
            [candidate, sibling],
            [(candidate, "binder-free-candidate")],
            requestedRegion: new Rect(16, 16, 16, 16),
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["candidate"] = candidate,
                ["producer"] = producer,
            });
    }

    private static RenderFragmentReference Shader(
        RenderFragmentReference input,
        ShaderDescription description)
        => new(
            RenderFragmentKind.Shader,
            description.Bounds.TransformBounds(input.Bounds),
            input.EffectiveScale,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [input],
            new ShaderRenderFragmentPayload(description),
            RenderFragmentHitTest.Bounds);

    private static Scenario OpacityMaskCandidate(float outputScale)
    {
        RenderFragmentReference primary = Pure(scale: EffectiveScale.At(0.5f));
        RenderFragmentReference dependency = Pure();
        var opacityMask = new RenderFragmentReference(
            RenderFragmentKind.OpacityMask,
            s_bounds,
            EffectiveScale.At(0.5f),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [primary, dependency],
            payload: null,
            RenderFragmentHitTest.Bounds);
        return Build(
            [primary, dependency, opacityMask],
            [opacityMask],
            [(opacityMask, "mask")],
            outputScale: outputScale,
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["dependency"] = dependency,
            });
    }

    private static RenderFragmentReference ValueReplayMap(
        RenderFragmentReference input,
        EffectiveScale scale,
        string key,
        Rect? bounds = null,
        RenderBoundsContract? boundsContract = null,
        RenderScaleContract? scaleContract = null)
    {
        TargetScopeDescription description = TargetScopeDescription.CreateValueReplayMap(
            key,
            static (session, replayKey) => session.Canvas.Use(_ => session.ReplayInput()),
            boundsContract ?? RenderBoundsContract.Identity,
            RenderHitTestContract.AnyInput,
            scaleContract ?? RenderScaleContract.PreserveInputSupply,
            deviceGridSensitivity: RenderDeviceGridSensitivity.Insensitive,
            deviceGridMapping: RenderDeviceGridMapping.Preserved);
        return new RenderFragmentReference(
            RenderFragmentKind.TargetScope,
            bounds ?? input.Bounds,
            scale,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [input],
            new TargetScopeRenderFragmentPayload(description),
            RenderFragmentHitTest.Bounds);
    }

    private static RenderFragmentReference AuthoredTargetScope(
        RenderFragmentReference input,
        RenderScaleContract scale,
        RenderScopeTransformSpace transformSpace)
    {
        TargetScopeDescription description = TargetScopeDescription.Create(
            (byte)0,
            static (session, _) => session.ReplayInput(),
            RenderBoundsContract.Identity,
            RenderHitTestContract.AnyInput,
            scale,
            RenderDeviceGridSensitivity.Insensitive,
            RenderDeviceGridMapping.Remapped,
            transformSpace);
        return new RenderFragmentReference(
            RenderFragmentKind.TargetScope,
            input.Bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: false,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [input],
            new TargetScopeRenderFragmentPayload(description),
            RenderFragmentHitTest.Bounds);
    }

    private static RenderFragmentReference RawTargetScope(
        RenderFragmentReference input,
        RenderScaleContract scale)
    {
        RawTargetScopeDescription description = RawTargetScopeDescription.CreateRequestLocal(
            static session => session.ReplayInput(),
            RenderBoundsContract.Identity,
            RenderHitTestContract.AnyInput,
            scale);
        return new RenderFragmentReference(
            RenderFragmentKind.RawTargetScope,
            input.Bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: false,
            hasTargetEffects: true,
            hasOpaqueExternalWork: true,
            [input],
            new RawTargetScopeRenderFragmentPayload(description),
            RenderFragmentHitTest.Bounds);
    }

    private static EffectiveScale ReduceSupplyByFour(EffectiveScale inputSupply)
        => inputSupply.IsUnbounded ? EffectiveScale.Unbounded : EffectiveScale.At(inputSupply.Value / 4);

    private static EffectiveScale QuadrupleDemand(EffectiveScale outputDemand)
        => EffectiveScale.At(outputDemand.Value * 4);

    private static EffectiveScale ScaleDemandByOneMillion(EffectiveScale outputDemand)
        => EffectiveScale.At(outputDemand.Value * 1_000_000);

    private static RenderRequest NewRequest()
        => new(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Frame,
            cachePolicy: RenderCacheOptions.Enabled,
            targetDomain: s_bounds));

    private static RenderNodeRenderer CreateFrameRenderer(RenderNode node)
        => new(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_bounds,
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
            Purpose = RenderRequestPurpose.Frame,
        });

    private static Scenario SingleCandidate(
        Rect? requestedRegion = null,
        float outputScale = 1,
        RenderRequestPurpose purpose = RenderRequestPurpose.Frame,
        Rect? bounds = null,
        object? candidateKey = null,
        FusionMode fusionMode = FusionMode.Enabled)
    {
        RenderFragmentReference source = Pure(bounds: bounds);
        return Build(
            [source],
            [source],
            [(source, candidateKey ?? "source")],
            requestedRegion,
            outputScale,
            purpose,
            fusionMode: fusionMode);
    }

    private static void AssertMiss(
        Scenario scenario,
        RenderCacheResolutionContext context,
        IRenderCacheLookup lookup)
    {
        using (scenario)
        {
            RenderCacheResolution resolution = Resolve(scenario, lookup, context);
            Assert.That(GetHits(resolution), Is.Empty);
            Assert.That(resolution.MissCaptureCount, Is.EqualTo(1));
        }
    }

    private static RenderCacheDecision[] GetHits(RenderCacheResolution resolution)
        => [.. resolution.Decisions.Where(static decision => decision.Kind == RenderCacheResolutionKind.Hit)];

    private static RenderCacheDecision GetDecision(
        RenderCacheResolution resolution,
        RenderCacheCandidateId candidateId)
        => resolution.Decisions[checked((int)candidateId.Value - 1)];

    private static RenderCacheDecision[] GetMissCaptures(RenderCacheResolution resolution)
        => [.. resolution.Decisions.Where(
            static decision => decision.Kind == RenderCacheResolutionKind.MissCapture)];

    private static RenderCacheResolution Resolve(
        Scenario scenario,
        IRenderCacheLookup? lookup = null,
        RenderCacheResolutionContext? context = null)
        => ResolvePlanning(scenario, lookup, context).Resolution;

    private static RenderCachePlanningResult ResolvePlanning(
        Scenario scenario,
        IRenderCacheLookup? lookup = null,
        RenderCacheResolutionContext? context = null)
        => new RenderCacheResolver().Resolve(
            scenario.Request,
            scenario.Graph,
            scenario.Regions,
            RenderRequestCompiler.ResolveRoots(scenario.Graph),
            context ?? s_context,
            lookup);

    private static Scenario Build(
        IReadOnlyList<RenderFragmentReference> references,
        IReadOnlyList<RenderFragmentReference> roots,
        IReadOnlyList<(RenderFragmentReference Reference, object Key)> candidates,
        Rect? requestedRegion = null,
        float outputScale = 1,
        RenderRequestPurpose purpose = RenderRequestPurpose.Frame,
        IReadOnlyDictionary<string, RenderFragmentReference>? names = null,
        bool stopAtMetadata = false,
        float maxWorkingScale = float.PositiveInfinity,
        RenderCacheRules? cacheRules = null,
        FusionMode fusionMode = FusionMode.Enabled)
    {
        var options = new RenderRequestOptions(
            RenderIntent.Preview,
            purpose,
            targetDomain: s_bounds,
            requestedRegion: requestedRegion,
            outputScale: outputScale,
            maxWorkingScale: maxWorkingScale,
            cachePolicy: new RenderCacheOptions(
                IsEnabled: true,
                cacheRules ?? RenderCacheRules.Default),
            fusionMode: fusionMode);
        var request = new RenderRequest(options);
        var builder = new RecordedRenderGraphBuilder(request.Id);
        foreach (RenderFragmentReference reference in references)
            builder.AddFragment(reference);

        var candidateIds = new Dictionary<RenderFragmentReference, RenderCacheCandidateId>(
            ReferenceEqualityComparer.Instance);
        foreach ((RenderFragmentReference reference, object key) in candidates)
        {
            candidateIds.Add(
                reference,
                builder.AddCacheCandidate(reference.Id!.Value, key));
        }
        foreach (RenderFragmentReference root in roots)
            builder.PublishRoot(root.Id!.Value);

        RecordedRenderGraph graph = builder.Build();
        request.TransitionTo(RenderRequestState.Recording);
        request.TransitionTo(RenderRequestState.Recorded);
        _ = TargetDependencyLowerer.Lower([.. roots], options.TargetDomain);
        request.TransitionTo(RenderRequestState.TargetDependenciesLowered);
        request.TransitionTo(RenderRequestState.MetadataResolved);
        RegionAnalysis regions = new RegionAnalyzer().Analyze(options, roots);
        if (!stopAtMetadata)
            request.TransitionTo(RenderRequestState.RegionsResolved);

        return new Scenario(request, graph, regions, candidateIds, names);
    }

    private static RenderFragmentReference Pure(
        IReadOnlyList<RenderFragmentReference>? inputs = null,
        object? payload = null,
        Rect? bounds = null,
        EffectiveScale? scale = null)
    {
        inputs ??= [];
        return new RenderFragmentReference(
            RenderFragmentKind.ContributeValues,
            bounds ?? s_bounds,
            scale ?? EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: inputs.Any(static item => item.HasTargetEffects),
            hasOpaqueExternalWork: inputs.Any(static item => item.HasOpaqueExternalWork),
            [.. inputs],
            payload,
            RenderFragmentHitTest.Bounds);
    }

    private static RenderFragmentReference FixedScaleMap(
        RenderFragmentReference input,
        float authoredScale,
        float resolvedScale)
    {
        OpaqueRenderDescription description = OpaqueRenderDescription.CreateRequestLocal(
            static _ => { },
            OpaqueRenderBoundsContract.Map(RenderBoundsContract.Identity),
            RenderHitTestContract.AnyInput,
            RenderValueCardinality.Single,
            RenderScaleContract.Custom(
                new FixedScaleResolver(authoredScale).Resolve));
        return new RenderFragmentReference(
            RenderFragmentKind.OpaqueMap,
            s_bounds,
            EffectiveScale.At(resolvedScale),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: true,
            [input],
            new OpaqueRenderFragmentPayload(
                OpaqueRenderTopology.Map,
                description,
                [RenderInputReadback.None]),
            RenderFragmentHitTest.Bounds);
    }

    private static RenderFragmentReference Boundary(
        RenderFragmentKind kind,
        RenderFragmentReference child)
    {
        object payload;
        RenderValueCardinality cardinality;
        bool contributes;
        bool canBeUsed;
        IReadOnlyList<RenderFragmentReference> inputs;
        switch (kind)
        {
            case RenderFragmentKind.TargetCommand:
                payload = new TargetCommandRenderFragmentPayload(
                    TargetCommandDescription.Create(
                        "command",
                        static (_, _) => { },
                        TargetRegion.Region(s_bounds),
                        Rect.Empty,
                        RenderHitTestContract.None),
                    []);
                cardinality = RenderValueCardinality.None;
                contributes = false;
                canBeUsed = false;
                inputs = [child];
                break;
            case RenderFragmentKind.RawTargetScope:
                payload = new RawTargetScopeRenderFragmentPayload(
                    RawTargetScopeDescription.CreateRequestLocal(
                        static _ => { },
                        RenderBoundsContract.Identity,
                        RenderHitTestContract.AnyInput,
                        RenderScaleContract.PreserveInputSupply));
                cardinality = RenderValueCardinality.Single;
                contributes = true;
                canBeUsed = false;
                inputs = [child];
                break;
            case RenderFragmentKind.TargetCapture:
                payload = new TargetCaptureRenderFragmentPayload(
                    TargetCaptureDescription.Create(
                        TargetRegion.Region(s_bounds),
                        s_bounds,
                        RenderHitTestContract.None,
                        TargetCaptureScaleContract.MaterializeAtWorkingScale));
                cardinality = RenderValueCardinality.Single;
                contributes = false;
                canBeUsed = true;
                inputs = [];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return new RenderFragmentReference(
            kind,
            kind == RenderFragmentKind.TargetCommand ? Rect.Empty : s_bounds,
            kind == RenderFragmentKind.TargetCommand ? EffectiveScale.Unbounded : EffectiveScale.At(1),
            cardinality,
            contributes,
            canBeUsed,
            hasTargetEffects: true,
            hasOpaqueExternalWork: kind == RenderFragmentKind.RawTargetScope,
            [.. inputs],
            payload,
            RenderFragmentHitTest.None);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly IReadOnlyDictionary<RenderFragmentReference, RenderCacheCandidateId> _candidateIds;
        private readonly IReadOnlyDictionary<string, RenderFragmentReference>? _names;

        public Scenario(
            RenderRequest request,
            RecordedRenderGraph graph,
            RegionAnalysis regions,
            IReadOnlyDictionary<RenderFragmentReference, RenderCacheCandidateId> candidateIds,
            IReadOnlyDictionary<string, RenderFragmentReference>? names)
        {
            Request = request;
            Graph = graph;
            Regions = regions;
            _candidateIds = candidateIds;
            _names = names;
        }

        public RenderRequest Request { get; }

        public RecordedRenderGraph Graph { get; }

        public RegionAnalysis Regions { get; }

        public RenderCacheCandidateId Candidate(RenderFragmentReference reference)
            => _candidateIds[reference];

        public RenderCacheCandidateId Candidate(string name)
            => Candidate(_names![name]);

        public RenderFragmentReference Named(string name)
            => _names![name];

        public void Dispose() => Request.Dispose();
    }

    private sealed class RecordingLookup : IRenderCacheLookup
    {
        private readonly List<RenderCacheEntry> _entries = [];

        public List<object> RequestedKeys { get; } = [];

        public void Add(RenderCacheDecision capture)
        {
            Assert.That(capture.Kind, Is.EqualTo(RenderCacheResolutionKind.MissCapture));
            _entries.Add(new RenderCacheEntry(capture.Identity!, new object()));
        }

        public void AddRange(IEnumerable<RenderCacheDecision> captures)
        {
            foreach (RenderCacheDecision capture in captures)
                Add(capture);
        }

        public bool TryGet(
            RenderCacheCandidate candidate,
            RenderOutputCacheIdentity identity,
            out RenderCacheEntry? entry)
        {
            RequestedKeys.Add(candidate.CacheKey);
            entry = _entries.FirstOrDefault(item => item.Identity.Equals(identity));
            return entry is not null;
        }
    }

    private sealed class CollisionLookup(RenderCacheEntry entry) : IRenderCacheLookup
    {
        public bool TryGet(
            RenderCacheCandidate candidate,
            RenderOutputCacheIdentity identity,
            out RenderCacheEntry? result)
        {
            result = entry;
            return true;
        }
    }

    private sealed class FirstIdentityOnlyLookup : IRenderCacheLookup
    {
        private RenderOutputCacheIdentity? _firstIdentity;

        public bool TryGet(
            RenderCacheCandidate candidate,
            RenderOutputCacheIdentity identity,
            out RenderCacheEntry? result)
        {
            if (_firstIdentity is null)
            {
                _firstIdentity = identity;
                result = new RenderCacheEntry(identity, new object());
                return true;
            }

            if (_firstIdentity.Equals(identity))
            {
                result = new RenderCacheEntry(identity, new object());
                return true;
            }

            result = null;
            return false;
        }
    }

    private sealed class DelayedIdentityHitLookup(IReadOnlyDictionary<object, int> hitThresholds)
        : IRenderCacheLookup
    {
        private readonly Dictionary<object, List<RenderOutputCacheIdentity>> _identities = [];

        public bool TryGet(
            RenderCacheCandidate candidate,
            RenderOutputCacheIdentity identity,
            out RenderCacheEntry? result)
        {
            if (!_identities.TryGetValue(candidate.CacheKey, out var identities))
            {
                identities = [];
                _identities.Add(candidate.CacheKey, identities);
            }

            int identityIndex = identities.FindIndex(item => item.Equals(identity));
            if (identityIndex < 0)
            {
                identities.Add(identity);
                identityIndex = identities.Count - 1;
            }

            bool hit = identityIndex + 1 >= hitThresholds[candidate.CacheKey];
            result = hit
                ? new RenderCacheEntry(identity, new object())
                : null;
            return hit;
        }
    }

    private sealed record RuntimeValue(int Value);

    private sealed record FixedScaleResolver(float Scale)
    {
        public float Resolve(RenderScaleContext _) => Scale;
    }

    private sealed record CollidingKey(string Value)
    {
        public override int GetHashCode() => 7;
    }

    private sealed class PreparationCountingNode : RenderNode
    {
        public int PrepareCount { get; private set; }

        public override void PrepareForRequest(RenderNodePreparation preparation) => PrepareCount++;

        public override void Process(RenderNodeContext context)
        {
            context.Publish(context.OpaqueSource(OpaqueRenderDescription.Create(
                "prepared",
                static (_, _) => { },
                OpaqueRenderBoundsContract.Source(s_bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale)));
        }
    }

    private sealed class FailsWhileSetNode : RenderNode
    {
        public const string Message = "The recording failed.";

        private bool _fail;

        public bool Fail
        {
            get => _fail;
            set
            {
                _fail = value;
                MarkChanged();
            }
        }

        public override void Process(RenderNodeContext context)
        {
            if (Fail)
                throw new InvalidOperationException(Message);

            context.Publish(context.OpaqueSource(OpaqueRenderDescription.Create(
                "recorded",
                static (_, _) => { },
                OpaqueRenderBoundsContract.Source(s_bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale)));
        }
    }

    private sealed class RecordsWithExplicitInputsNode(RenderNode child) : RenderNode
    {
        public override void Process(RenderNodeContext context)
            => context.PublishRange(context.RecordNode(child, []));
    }

    private sealed class CacheableNode(bool disableCache) : RenderNode
    {
        private static readonly RenderResourceSlot<ExecutionProbe> s_probeSlot = new();
        private readonly ExecutionProbe _probe = new();

        public int ExecuteCount => _probe.Count;

        public override void Process(RenderNodeContext context)
        {
            if (disableCache)
                context.DisableRenderCache();

            RenderResource<ExecutionProbe> probe = context.Borrow(_probe);
            OpaqueRenderDescription description = OpaqueRenderDescription.Create(
                "stable",
                static (session, _) => session.UseResource(
                    s_probeSlot,
                    static probe => probe.Record()),
                OpaqueRenderBoundsContract.Source(s_bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale,
                resources: [s_probeSlot.Bind(probe)]);
            context.Publish(context.OpaqueSource(description));
        }
    }

    private sealed class SolidCacheNode(bool throwOnExecute = false, bool disableCache = false) : RenderNode
    {
        private static readonly RenderResourceSlot<Brush.Resource> s_fillSlot = new();

        public override void Process(RenderNodeContext context)
        {
            if (disableCache) context.DisableRenderCache();
            Brush.Resource fill = Brushes.Resource.Red;
            RenderResource<Brush.Resource> fillResource = context.Borrow(fill);
            RenderResource<SolidCacheProbe> probeResource = context.Borrow(_probe);
            OpaqueRenderDescription description = OpaqueRenderDescription.Create(
                throwOnExecute,
                static (session, shouldThrow) =>
                    session.UseResource(s_probeSlot, probe =>
                    {
                        probe.Record();
                        if (shouldThrow)
                            throw new InvalidOperationException("injected execution failure");

                        session.UseResource(s_fillSlot, currentFill =>
                        {
                            using OpaqueRenderOutput output = session.CreateOutput(s_bounds);
                            output.Canvas.Use(canvas => canvas.DrawRectangle(s_bounds, currentFill, pen: null));
                            session.Publish(output);
                        });
                    }),
                OpaqueRenderBoundsContract.Source(s_bounds),
                RenderHitTestContract.OutputBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.MaterializeAtWorkingScale,
                resources: [s_fillSlot.Bind(fillResource), s_probeSlot.Bind(probeResource)]);
            context.Publish(context.OpaqueSource(description));
        }

        private static readonly RenderResourceSlot<SolidCacheProbe> s_probeSlot = new();
        private readonly SolidCacheProbe _probe = new();

        public int ExecuteCount => _probe.Count;

        public Action? OnExecute
        {
            get => _probe.OnExecute;
            set => _probe.OnExecute = value;
        }

    }

    private sealed class SolidCacheProbe
    {
        public int Count { get; private set; }

        public Action? OnExecute { get; set; }

        public void Record()
        {
            Count++;
            OnExecute?.Invoke();
        }
    }
}

internal sealed partial class OptOutNodeDrawable(Func<RenderNode> createNode) : Drawable
{
    private void RenderContent(GraphicsContext2D context)
        => context.DrawNode(0, _ => createNode(), static (_, _) => false);

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => new(64, 64);

        protected override void OnDraw(GraphicsContext2D context) => RequireOriginal().RenderContent(context);
    }
}
