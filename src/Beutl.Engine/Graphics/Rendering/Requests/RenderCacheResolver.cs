using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Media;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed record RenderMaterializationDemandResolution(
    IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> Demands,
    IReadOnlySet<RenderFragmentReference> PreviewDropEligibleMaterializations);

/// <summary>
/// Resolves cache candidates only after target dependencies, metadata, and required regions are known. It does
/// not mutate the recorded graph: substitutions and capture points refer back to the original producer, leaving
/// every fragment input and target-token edge intact.
/// </summary>
internal sealed partial class RenderCacheResolver
{
    private const int MaximumResolutionPasses = 4;

    /// <summary>
    /// Counts the final sweeps over the candidates, so a test can pin that a request none of whose candidates can
    /// capture or hit skips it.
    /// </summary>
    internal int FinalResolutionCount { get; private set; }

    public RenderCachePlanningResult Resolve(
        RenderRequest request,
        RecordedRenderGraph graph,
        RegionAnalysis regions,
        IReadOnlyList<RenderFragmentReference> roots,
        RenderCacheResolutionContext context,
        IRenderCacheLookup? lookup,
        IReadOnlySet<RenderFragmentReference>? depthRequiredFragments = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(roots);
        ValidateRequest(request, graph);

        // Fast path: when caching is inactive or there are no candidates, every candidate (if any) bypasses.
        // Skip ResolverIndex construction and fixed-point iteration completely.
        if (graph.CacheCandidates.IsDefaultOrEmpty
            || !request.Options.CachePolicy.IsEnabled
            || request.Options.Purpose is RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest
            || (!context.AllowPersistentLookup && !context.AllowCapturePublication))
        {
            RenderMaterializationDemandResolution demandResolution =
                RenderMaterializationDemandResolver.Resolve(
                    roots,
                    request.Options.OutputScale,
                    request.Options.MaxWorkingScale,
                    RenderMaterializationDemandResolver.EmptyReferences,
                    graph);
            return new RenderCachePlanningResult(
                CreateBypassResolution(graph),
                demandResolution.Demands,
                demandResolution.PreviewDropEligibleMaterializations);
        }

        var index = new ResolverIndex(graph);
        var lookupMemo = new LookupMemo(lookup, depthRequiredFragments, graph);
        var planningBoundaries = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        RenderMaterializationDemandResolution? uncachedDemandResolution = null;
        // Selecting a hit or miss changes a fragment from target replay to value
        // materialization, which can change descendant density and therefore identity.
        // Resolve every candidate independently while finding the fixed point. Parent-hit
        // supersedence is an execution selection and must not remove a child from density
        // planning before the ancestor identity that selected the hit is stable.
        for (int pass = 1; pass <= MaximumResolutionPasses; pass++)
        {
            RenderMaterializationDemandResolution demandResolution =
                RenderMaterializationDemandResolver.Resolve(
                    roots,
                    request.Options.OutputScale,
                    request.Options.MaxWorkingScale,
                    planningBoundaries,
                    graph);
            IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands = demandResolution.Demands;
            uncachedDemandResolution ??= demandResolution;
            HashSet<RenderFragmentReference> nextPlanningBoundaries =
                ResolvePlanningBoundaries(
                    request,
                    index,
                    regions,
                    demands,
                    context,
                    lookupMemo);
            if (nextPlanningBoundaries.SetEquals(planningBoundaries))
            {
                // A candidate that could capture or hit is a planning boundary, so with none every one bypasses,
                // and neither another sweep nor the candidates' topology can change a decision.
                if (planningBoundaries.Count == 0)
                {
                    return new RenderCachePlanningResult(
                        CreateBypassResolution(graph),
                        demands,
                        demandResolution.PreviewDropEligibleMaterializations);
                }

                FinalResolutionCount++;
                RenderCacheResolution resolution = ResolveFinal(
                    request,
                    index,
                    regions,
                    demands,
                    context,
                    lookupMemo);
                return new RenderCachePlanningResult(
                    resolution,
                    demands,
                    demandResolution.PreviewDropEligibleMaterializations);
            }

            planningBoundaries = nextPlanningBoundaries;
        }

        return CreateUnstableBoundaryFallback(graph, uncachedDemandResolution!);
    }

    private static HashSet<RenderFragmentReference> ResolvePlanningBoundaries(
        RenderRequest request,
        ResolverIndex index,
        RegionAnalysis regions,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        RenderCacheResolutionContext context,
        LookupMemo lookupMemo)
    {
        var result = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        Dictionary<RenderFragmentReference, RenderFragmentOutputIdentity>? identityMemo =
            context.AllowCapturePublication
                ? null
                : new(ReferenceEqualityComparer.Instance);
        foreach (RenderCacheCandidate candidate in index.Graph.CacheCandidates)
        {
            RenderFragmentReference reference = index.Graph.GetFragment(candidate.FragmentId);
            CandidateEvaluation evaluation = EvaluateCandidate(
                request,
                reference,
                regions,
                context,
                materializationDemands,
                index);
            if (!evaluation.IsEligible)
                continue;

            if (context.AllowCapturePublication)
            {
                result.Add(reference);
                continue;
            }

            RenderOutputCacheIdentity identity = CreateIdentity(
                request,
                candidate,
                reference,
                evaluation,
                context,
                materializationDemands,
                identityMemo!);
            if (context.AllowPersistentLookup
                && lookupMemo.TryGet(candidate, identity, out _))
            {
                result.Add(reference);
            }
        }

        return result;
    }

    private static RenderCacheResolution ResolveFinal(
        RenderRequest request,
        ResolverIndex index,
        RegionAnalysis regions,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        RenderCacheResolutionContext context,
        LookupMemo lookupMemo)
    {
        CandidateTopology? topology =
            context.AllowPersistentLookup
            && lookupMemo.HasLookup
            && index.Graph.CacheCandidates.Length > 1
                ? index.GetTopology()
                : null;
        IReadOnlyList<RenderCacheCandidate> candidates = topology is null
            ? index.Graph.CacheCandidates
            : topology.ParentFirst;
        var identityMemo = new Dictionary<RenderFragmentReference, RenderFragmentOutputIdentity>(
            ReferenceEqualityComparer.Instance);
        var decisions = new RenderCacheDecision[index.Graph.CacheCandidates.Length];
        var selectedHits = new List<RenderCacheCandidateId>();
        foreach (RenderCacheCandidate candidate in candidates)
        {
            if (topology is not null)
            {
                RenderCacheCandidateId superseding = default;
                for (int hit = 0; hit < selectedHits.Count; hit++)
                {
                    if (topology.Descendants[selectedHits[hit]].Contains(candidate.Id))
                    {
                        superseding = selectedHits[hit];
                        break;
                    }
                }

                if (superseding.Value > 0)
                {
                    decisions[GetCandidateIndex(candidate.Id)] = Superseded(candidate);
                    continue;
                }
            }

            RenderCacheDecision decision = ResolveCandidate(
                request,
                candidate,
                index.Graph.GetFragment(candidate.FragmentId),
                regions,
                context,
                materializationDemands,
                lookupMemo,
                identityMemo,
                index);
            decisions[GetCandidateIndex(candidate.Id)] = decision;
            if (decision.Kind == RenderCacheResolutionKind.Hit)
                selectedHits.Add(candidate.Id);
        }

        return new RenderCacheResolution(ImmutableCollectionsMarshal.AsImmutableArray(decisions));
    }

    private static void ValidateRequest(
        RenderRequest request,
        RecordedRenderGraph graph)
    {
        if (request.Id != graph.RequestId)
        {
            throw new ArgumentException(
                "The recorded graph belongs to a different render request.",
                nameof(graph));
        }
        if (request.State != RenderRequestState.RegionsResolved)
        {
            throw new InvalidOperationException(
                "Render-cache resolution requires completed graph, target-dependency, metadata, and region discovery.");
        }
    }

    private static RenderCacheResolution CreateBypassResolution(RecordedRenderGraph graph)
    {
        ImmutableArray<RenderCacheCandidate> candidates = graph.CacheCandidates;
        if (candidates.IsDefaultOrEmpty)
            return new RenderCacheResolution([]);

        var decisions = new RenderCacheDecision[candidates.Length];
        foreach (RenderCacheCandidate candidate in candidates)
            decisions[GetCandidateIndex(candidate.Id)] = Bypass(candidate);

        return new RenderCacheResolution(ImmutableCollectionsMarshal.AsImmutableArray(decisions));
    }

    private static RenderCachePlanningResult CreateUnstableBoundaryFallback(
        RecordedRenderGraph graph,
        RenderMaterializationDemandResolution uncachedDemandResolution)
    {
        return new RenderCachePlanningResult(
            CreateBypassResolution(graph),
            uncachedDemandResolution.Demands,
            uncachedDemandResolution.PreviewDropEligibleMaterializations);
    }

    private static RenderCacheDecision Superseded(RenderCacheCandidate candidate)
        => new(
            candidate,
            RenderCacheResolutionKind.Superseded,
            null,
            null);

    private static int GetCandidateIndex(RenderCacheCandidateId id)
        => checked((int)id.Value - 1);

    private static RenderCacheDecision ResolveCandidate(
        RenderRequest request,
        RenderCacheCandidate candidate,
        RenderFragmentReference reference,
        RegionAnalysis regions,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        LookupMemo lookupMemo,
        IDictionary<RenderFragmentReference, RenderFragmentOutputIdentity> identityMemo,
        ResolverIndex index)
    {
        CandidateEvaluation evaluation = EvaluateCandidate(
            request,
            reference,
            regions,
            context,
            materializationDemands,
            index);
        if (!evaluation.IsEligible)
            return Bypass(candidate);

        RenderOutputCacheIdentity identity = CreateIdentity(
            request,
            candidate,
            reference,
            evaluation,
            context,
            materializationDemands,
            identityMemo);

        if (context.AllowPersistentLookup
            && lookupMemo.TryGet(candidate, identity, out RenderCacheEntry? entry))
        {
            return new RenderCacheDecision(
                candidate,
                RenderCacheResolutionKind.Hit,
                null,
                entry);
        }

        if (!context.AllowCapturePublication)
            return Bypass(candidate);

        return new RenderCacheDecision(
            candidate,
            RenderCacheResolutionKind.MissCapture,
            identity,
            null);
    }

    private static RenderOutputCacheIdentity CreateIdentity(
        RenderRequest request,
        RenderCacheCandidate candidate,
        RenderFragmentReference reference,
        CandidateEvaluation evaluation,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        IDictionary<RenderFragmentReference, RenderFragmentOutputIdentity> identityMemo)
        => new(
            candidate.CacheKey,
            RenderFragmentOutputIdentity.Create(
                reference,
                graphRequestId: request.Id,
                materializationDemands,
                identityMemo,
                request.Options.OutputScale,
                request.Options.MaxWorkingScale),
            evaluation.Metadata.Bounds,
            evaluation.Coverage,
            evaluation.Density,
            context.Format,
            request.Options.Intent,
            request.Options.Purpose,
            request.Options.FusionMode,
            context.DeviceContext,
            evaluation.DeviceGridOffset);

    private static CandidateEvaluation EvaluateCandidate(
        RenderRequest request,
        RenderFragmentReference reference,
        RegionAnalysis regions,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        ResolverIndex index)
    {
        if (!request.Options.CachePolicy.IsEnabled || request.HasCacheDisabledInput(reference))
            return CandidateEvaluation.Bypass;
        if (request.Options.Purpose is RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest)
            return CandidateEvaluation.Bypass;
        if (!context.AllowPersistentLookup && !context.AllowCapturePublication)
            return CandidateEvaluation.Bypass;
        if (!reference.CanBeUsedAsValueInput || reference.ValueCardinality.Maximum == 0)
            return CandidateEvaluation.Bypass;
        if (reference.Kind == RenderFragmentKind.MaterializedInput
            && reference.Payload is MaterializedInputRenderFragmentPayload input
            && !BufferDimensionBudget.EngineCeiling.Fits(input.Description.Placement.DeviceBounds.Size))
        {
            return CandidateEvaluation.Bypass;
        }

        RenderFragmentId fragmentId = reference.Id
            ?? throw new InvalidOperationException("A cache candidate refers to an uncommitted fragment.");
        int fragmentIndex = checked((int)fragmentId.Value - 1);
        if (index.ContainsRawTargetWork(fragmentIndex))
            return CandidateEvaluation.Bypass;
        if (index.HasExternalTargetDependency(fragmentIndex))
            return CandidateEvaluation.Bypass;
        if (!regions.FragmentRequirements.TryGetValue(fragmentId, out RequiredRegion requirement)
            || !regions.Metadata.TryGetValue(fragmentId, out ResolvedFragmentMetadata metadata))
        {
            return CandidateEvaluation.Bypass;
        }
        if (requirement.IsEmpty)
            return CandidateEvaluation.Bypass;

        float density = ResolveMaterializationDensity(
            reference,
            materializationDemands,
            regions);
        bool isDeviceGridAffected = index.IsDeviceGridAffected(fragmentIndex);
        if (index.IsTransformDependent(fragmentIndex)
            || (isDeviceGridAffected
                && DeviceGridAlignment.NormalizePhase(context.DeviceGridOffset, density) != default))
        {
            return CandidateEvaluation.Bypass;
        }

        if (!TryResolveCacheCaptureSize(
                reference,
                regions,
                metadata,
                requirement,
                density,
                out PixelSize captureSize))
        {
            return CandidateEvaluation.Bypass;
        }
        if (!request.Options.CachePolicy.Rules.Match(captureSize))
        {
            return CandidateEvaluation.Bypass;
        }

        return CandidateEvaluation.Eligible(
            metadata,
            requirement,
            density,
            isDeviceGridAffected
                ? context.DeviceGridOffset
                : default);
    }

    private static bool TryResolveCacheCaptureSize(
        RenderFragmentReference reference,
        RegionAnalysis regions,
        ResolvedFragmentMetadata metadata,
        RequiredRegion requirement,
        float density,
        out PixelSize result)
    {
        if (reference.Kind == RenderFragmentKind.ContributeValues
            && !reference.Inputs.IsDefaultOrEmpty)
        {
            if (reference.Inputs.Length != 1
                || reference.Inputs[0].Id is not { } inputId
                || !regions.Metadata.TryGetValue(inputId, out ResolvedFragmentMetadata inputMetadata)
                || !regions.FragmentRequirements.TryGetValue(inputId, out RequiredRegion inputRequirement))
            {
                result = default;
                return false;
            }

            RenderFragmentReference input = reference.Inputs[0];
            return TryResolveCacheCaptureSize(
                input,
                regions,
                inputMetadata,
                inputRequirement,
                RenderMaterializationDensityPolicy.Clamp(input, density, regions),
                out result);
        }

        if (reference.Kind == RenderFragmentKind.MaterializedInput
            && reference.Payload is MaterializedInputRenderFragmentPayload materializedInput)
        {
            result = materializedInput.Description.Placement.DeviceBounds.Size;
            return true;
        }

        Rect captureBounds = reference.Kind == RenderFragmentKind.Layer
                             && reference.Payload is LayerRenderFragmentPayload layer
            ? layer.Domain ?? reference.Bounds
            : reference.Kind is RenderFragmentKind.Opacity
                or RenderFragmentKind.OpacityMask
                or RenderFragmentKind.OpaqueSource
                or RenderFragmentKind.OpaqueMap
                or RenderFragmentKind.OpaqueCombine
                or RenderFragmentKind.OpaqueExpand
                or RenderFragmentKind.TargetCapture
                or RenderFragmentKind.BuiltInBackdropCapture
                ? reference.Bounds
                : requirement.IsFull
                    ? metadata.Bounds
                    : requirement.Value;
        PixelRect deviceBounds = PixelRect.FromRect(captureBounds, density);
        if (RenderMaterializationDensityPolicy.RequiresRasterApron(reference))
        {
            deviceBounds = RenderScaleUtilities.AddRasterApron(deviceBounds);
        }

        result = deviceBounds.Size;
        return true;
    }

    private static float ResolveMaterializationDensity(
        RenderFragmentReference reference,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        RegionAnalysis regions)
    {
        if (!materializationDemands.TryGetValue(reference, out EffectiveScale demand))
        {
            throw new InvalidOperationException(
                "A cache candidate is not reachable from the request publication roots.");
        }

        float density = demand.Value;
        return RenderMaterializationDensityPolicy.Clamp(reference, density, regions);
    }

    private static RenderCacheDecision Bypass(RenderCacheCandidate candidate)
        => new(
            candidate,
            RenderCacheResolutionKind.Bypass,
            null,
            null);

    private readonly record struct CandidateEvaluation(
        bool IsEligible,
        ResolvedFragmentMetadata Metadata,
        RequiredRegion Coverage,
        float Density,
        Vector DeviceGridOffset)
    {
        public static CandidateEvaluation Bypass => default;

        public static CandidateEvaluation Eligible(
            ResolvedFragmentMetadata metadata,
            RequiredRegion coverage,
            float density,
            Vector deviceGridOffset = default)
            => new(true, metadata, coverage, density, deviceGridOffset);
    }

    internal sealed record CandidateTopology(
        Dictionary<RenderCacheCandidateId, HashSet<RenderCacheCandidateId>> Descendants,
        RenderCacheCandidate[] ParentFirst);

    private sealed class LookupMemo(
        IRenderCacheLookup? lookup,
        IReadOnlySet<RenderFragmentReference>? depthRequiredFragments,
        RecordedRenderGraph graph)
    {
        private readonly Dictionary<RenderCacheCandidateId,
            Dictionary<RenderOutputCacheIdentity, RenderCacheEntry?>> _entries = [];

        public bool HasLookup => lookup is not null;

        public bool TryGet(
            RenderCacheCandidate candidate,
            RenderOutputCacheIdentity identity,
            out RenderCacheEntry? entry)
        {
            if (lookup is null)
            {
                entry = null;
                return false;
            }

            if (!_entries.TryGetValue(candidate.Id, out var candidates))
            {
                candidates = [];
                _entries.Add(candidate.Id, candidates);
            }
            else if (candidates.TryGetValue(identity, out entry))
            {
                return entry is not null;
            }

            bool found = lookup.TryGet(candidate, identity, out RenderCacheEntry? candidateEntry)
                         && candidateEntry is not null
                         && candidateEntry.Identity.Equals(identity);
            if (found
                && depthRequiredFragments is { Count: > 0 }
                && candidateEntry!.Payload is Cache.RenderNodeCachedOutput cachedOutput)
            {
                int fragIdx = checked((int)candidate.FragmentId.Value - 1);
                if ((uint)fragIdx < (uint)graph.Fragments.Length
                    && depthRequiredFragments.Contains(graph.Fragments[fragIdx])
                    && cachedOutput.Values.Any(static v => v.Depth is null))
                {
                    found = false;
                }
            }

            entry = found ? candidateEntry : null;
            candidates.Add(identity, entry);
            return found;
        }
    }

    private const int MaxDenseTopologyBitsetWords = 65_536;

    internal static CandidateTopology BuildCandidateTopology(
        RecordedRenderGraph graph)
        => BuildCandidateTopology(graph, MaxDenseTopologyBitsetWords);

    internal static CandidateTopology BuildCandidateTopology(
        RecordedRenderGraph graph,
        int maxDenseBitsetWords)
    {
        ImmutableArray<RenderCacheCandidate> candidates = graph.CacheCandidates;
        int candidateCount = candidates.Length;
        var result = new Dictionary<RenderCacheCandidateId, HashSet<RenderCacheCandidateId>>(candidateCount);
        if (candidateCount == 0)
            return new CandidateTopology(result, []);

        if (candidateCount == 1)
        {
            result.Add(candidates[0].Id, []);
            return new CandidateTopology(result, [candidates[0]]);
        }

        ImmutableArray<RenderFragmentReference> fragments = graph.Fragments;
        int fragmentCount = fragments.Length;
        Dictionary<int, List<int>>? sameFragmentGroups = null;
        var candidateFragIndices = new int[candidateCount];
        var firstCandidateAtFragment = new int[fragmentCount];
        Array.Fill(firstCandidateAtFragment, -1);

        for (int c = 0; c < candidateCount; c++)
        {
            int fragIdx = checked((int)candidates[c].FragmentId.Value - 1);
            candidateFragIndices[c] = fragIdx;
            int first = firstCandidateAtFragment[fragIdx];
            if (first < 0)
            {
                firstCandidateAtFragment[fragIdx] = c;
            }
            else
            {
                sameFragmentGroups ??= [];
                if (!sameFragmentGroups.TryGetValue(fragIdx, out List<int>? group))
                {
                    group = [first];
                    sameFragmentGroups.Add(fragIdx, group);
                }
                group.Add(c);
            }
        }

        int words = (candidateCount + 63) >> 6;
        if ((long)fragmentCount * words <= maxDenseBitsetWords)
        {
            PopulateDenseCandidateDescendants(
                fragments,
                candidates,
                candidateFragIndices,
                firstCandidateAtFragment,
                sameFragmentGroups,
                words,
                result);
        }
        else
        {
            PopulateSparseCandidateDescendants(
                fragments,
                candidates,
                candidateFragIndices,
                firstCandidateAtFragment,
                sameFragmentGroups,
                result);
        }

        var parentFirst = new RenderCacheCandidate[candidateCount];
        candidates.CopyTo(parentFirst);
        Array.Sort(parentFirst, (left, right) =>
        {
            int countCmp = result[right.Id].Count.CompareTo(result[left.Id].Count);
            return countCmp != 0 ? countCmp : right.AuthoredOrder.CompareTo(left.AuthoredOrder);
        });
        return new CandidateTopology(result, parentFirst);
    }

    private static void PopulateDenseCandidateDescendants(
        ImmutableArray<RenderFragmentReference> fragments,
        ImmutableArray<RenderCacheCandidate> candidates,
        int[] candidateFragIndices,
        int[] firstCandidateAtFragment,
        Dictionary<int, List<int>>? sameFragmentGroups,
        int words,
        Dictionary<RenderCacheCandidateId, HashSet<RenderCacheCandidateId>> result)
    {
        int fragmentCount = fragments.Length;
        int candidateCount = candidates.Length;

        // strictDescBits[frag * words + w]: candidates reachable strictly through frag.Inputs.
        var strictDescBits = new ulong[fragmentCount * words];

        // Forward topological pass: each fragment's strict descendants are the union of its inputs'
        // own candidates and strict descendants.
        for (int f = 0; f < fragmentCount; f++)
        {
            ImmutableArray<RenderFragmentReference> inputs = fragments[f].Inputs;
            if (inputs.IsDefaultOrEmpty)
                continue;

            int dstBase = f * words;
            for (int k = 0; k < inputs.Length; k++)
            {
                int srcIdx = checked((int)inputs[k].Id!.Value.Value - 1);
                int srcBase = srcIdx * words;
                for (int w = 0; w < words; w++)
                {
                    strictDescBits[dstBase + w] |= strictDescBits[srcBase + w];
                }

                int first = firstCandidateAtFragment[srcIdx];
                if (first >= 0)
                {
                    strictDescBits[dstBase + (first >> 6)] |= 1UL << (first & 63);
                    if (sameFragmentGroups is not null && sameFragmentGroups.TryGetValue(srcIdx, out List<int>? srcGroup))
                    {
                        for (int g = 1; g < srcGroup.Count; g++)
                        {
                            int other = srcGroup[g];
                            strictDescBits[dstBase + (other >> 6)] |= 1UL << (other & 63);
                        }
                    }
                }
            }
        }

        for (int c = 0; c < candidateCount; c++)
        {
            RenderCacheCandidate parent = candidates[c];
            int fragIdx = candidateFragIndices[c];
            int baseOffset = fragIdx * words;
            var descendants = new HashSet<RenderCacheCandidateId>();

            for (int w = 0; w < words; w++)
            {
                ulong bits = strictDescBits[baseOffset + w];
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    descendants.Add(candidates[(w << 6) + bit].Id);
                    bits &= bits - 1;
                }
            }

            AddSameFragmentDescendants(parent, c, fragIdx, candidates, sameFragmentGroups, descendants);
            result.Add(parent.Id, descendants);
        }
    }

    private static void PopulateSparseCandidateDescendants(
        ImmutableArray<RenderFragmentReference> fragments,
        ImmutableArray<RenderCacheCandidate> candidates,
        int[] candidateFragIndices,
        int[] firstCandidateAtFragment,
        Dictionary<int, List<int>>? sameFragmentGroups,
        Dictionary<RenderCacheCandidateId, HashSet<RenderCacheCandidateId>> result)
    {
        int fragmentCount = fragments.Length;
        int candidateCount = candidates.Length;
        var visitStamp = new int[fragmentCount];
        var stack = new Stack<int>();
        int stamp = 0;

        for (int c = 0; c < candidateCount; c++)
        {
            RenderCacheCandidate parent = candidates[c];
            int fragIdx = candidateFragIndices[c];
            var descendants = new HashSet<RenderCacheCandidateId>();

            ImmutableArray<RenderFragmentReference> rootInputs = fragments[fragIdx].Inputs;
            if (!rootInputs.IsDefaultOrEmpty)
            {
                if (stamp == int.MaxValue)
                {
                    Array.Clear(visitStamp);
                    stamp = 0;
                }

                stamp++;
                for (int k = 0; k < rootInputs.Length; k++)
                {
                    stack.Push(checked((int)rootInputs[k].Id!.Value.Value - 1));
                }

                while (stack.TryPop(out int cur))
                {
                    if (visitStamp[cur] == stamp)
                        continue;

                    visitStamp[cur] = stamp;

                    int first = firstCandidateAtFragment[cur];
                    if (first >= 0)
                    {
                        descendants.Add(candidates[first].Id);
                        if (sameFragmentGroups is not null && sameFragmentGroups.TryGetValue(cur, out List<int>? curGroup))
                        {
                            for (int g = 1; g < curGroup.Count; g++)
                            {
                                descendants.Add(candidates[curGroup[g]].Id);
                            }
                        }
                    }

                    ImmutableArray<RenderFragmentReference> curInputs = fragments[cur].Inputs;
                    if (!curInputs.IsDefaultOrEmpty)
                    {
                        for (int k = 0; k < curInputs.Length; k++)
                        {
                            int nextIdx = checked((int)curInputs[k].Id!.Value.Value - 1);
                            if (visitStamp[nextIdx] != stamp)
                                stack.Push(nextIdx);
                        }
                    }
                }
            }

            AddSameFragmentDescendants(parent, c, fragIdx, candidates, sameFragmentGroups, descendants);
            result.Add(parent.Id, descendants);
        }
    }

    private static void AddSameFragmentDescendants(
        RenderCacheCandidate parent,
        int candidateIndex,
        int fragIdx,
        ImmutableArray<RenderCacheCandidate> candidates,
        Dictionary<int, List<int>>? sameFragmentGroups,
        HashSet<RenderCacheCandidateId> descendants)
    {
        if (sameFragmentGroups is not null && sameFragmentGroups.TryGetValue(fragIdx, out List<int>? group))
        {
            for (int g = 0; g < group.Count; g++)
            {
                int otherIdx = group[g];
                if (otherIdx != candidateIndex && parent.AuthoredOrder > candidates[otherIdx].AuthoredOrder)
                    descendants.Add(candidates[otherIdx].Id);
            }
        }
    }
}
