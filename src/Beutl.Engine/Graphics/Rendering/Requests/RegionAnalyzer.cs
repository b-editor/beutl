using System.Collections.Immutable;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    /// <summary>
    /// Resolves forward metadata and measures the request, without deriving any region requirement.
    /// </summary>
    /// <remarks>
    /// Resolving forward metadata mutates the symbolic fragment bounds that target-scope lowering reads, so a
    /// caller that goes on to compile must re-lower and call <see cref="Analyze"/> when any symbolic metadata
    /// changed. Requirements derived here would come from the pre-mutation dependency plan and be discarded, so
    /// this entry point does not spend the propagation that produces them.
    /// </remarks>
    public RenderNodeMeasurement ResolveMeasurement(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
        => ResolveMeasurementPass(options, roots, targetDependencies).Measurement;

    internal MetadataPass ResolveMeasurementPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roots);

        return ResolveMetadataPass(options, roots, targetDependencies);
    }

    public RegionAnalysis Analyze(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roots);

        MetadataPass pass = ResolveMetadataPass(options, roots, targetDependencies);
        return AnalyzeFromMetadataPass(options, roots, targetDependencies, pass);
    }

    internal RegionAnalysis AnalyzeFromMetadataPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies,
        MetadataPass pass)
    {
        ImmutableArray<RenderFragmentReference> topologicalOrder = pass.TopologicalOrder;
        ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures = pass.BackingTargetBackdropCaptures;
        Rect?[] targetDomains = pass.TargetDomains;
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> metadata = pass.Metadata;
        RenderNodeMeasurement measurement = pass.Measurement;
        Rect finalCommitBounds = options.RequestedRegion switch
        {
            { Width: 0 } empty => empty,
            { Height: 0 } empty => empty,
            { } requested => requested.Intersect(measurement.OutputBounds),
            null => measurement.OutputBounds,
        };
        _ = RequiredRegion.Region(finalCommitBounds);

        int capacity = pass.MaxFragmentIndex;
        if (topologicalOrder.IsDefaultOrEmpty || capacity == 0)
        {
            return new RegionAnalysis(
                measurement,
                finalCommitBounds,
                DenseFragmentMap<RequiredRegion>.Empty,
                DenseFragmentMap<RequiredRegion>.Empty,
                metadata,
                backingTargetBackdropCaptures,
                isPreviewWorkingScaleClamped: false);
        }

        var fragmentRequirements = new RequiredRegion[capacity];
        for (int i = 0; i < roots.Count; i++)
        {
            RenderFragmentReference root = roots[i];
            RequiredRegion requirement = GetRootRequirement(
                root,
                finalCommitBounds,
                options.TargetDomain,
                options.OutputScale);
            UnionRequirement(fragmentRequirements, GetIndex(root), requirement);
        }

        var targetRequirements = new RequiredRegion[capacity];
        RenderFragmentReference?[] referencesById = pass.ReferencesById;
        ImmutableArray<TargetScopePlan> targetScopes = targetDependencies.Scopes;

        int[]? tokenProducers = null;
        int[]? scopeAncestorScratch = null;
        int[]? destinationPathScratch = null;
        int remainingPasses = checked(topologicalOrder.Length + targetDependencies.Steps.Length + 1);
        bool hasAnyTargetRequirement = false;
        bool hasAnyNonEmptyTargetRequirement = false;
        bool changed;
        do
        {
            changed = PropagateFragmentRequirements(
                topologicalOrder,
                targetDomains,
                fragmentRequirements,
                targetRequirements,
                ref hasAnyTargetRequirement,
                ref hasAnyNonEmptyTargetRequirement);

            if (hasAnyNonEmptyTargetRequirement && !targetDependencies.Steps.IsDefaultOrEmpty)
            {
                tokenProducers ??= BuildTokenProducerIndex(targetDependencies.Steps);
                changed |= PropagateTargetTokenRequirements(
                    targetDependencies,
                    tokenProducers,
                    targetScopes,
                    referencesById,
                    targetRequirements,
                    fragmentRequirements,
                    ref scopeAncestorScratch,
                    ref destinationPathScratch);
            }
            else
            {
                // Without any non-empty target token consumer, one reverse topological pass is exact.
                break;
            }

            remainingPasses--;
            if (changed && remainingPasses == 0)
            {
                throw new InvalidOperationException(
                    "Target-token region propagation did not converge within the finite request graph.");
            }
        }
        while (changed);

        var fragmentRegionEntries = new DenseFragmentMap<RequiredRegion>.Entry[capacity];
        DenseFragmentMap<RequiredRegion>.Entry[]? targetAccessEntries = hasAnyTargetRequirement
            ? new DenseFragmentMap<RequiredRegion>.Entry[capacity]
            : null;
        int targetAccessCount = 0;

        bool checkWorkingScale = options.CanReportPreviewWorkingScaleClamp;
        bool isWorkingScaleClamped = false;
        UncappedWorkingScaleResolver? uncapped = null;
        for (int i = 0; i < topologicalOrder.Length; i++)
        {
            RenderFragmentReference reference = topologicalOrder[i];
            int idx = GetIndex(reference);
            RequiredRegion requirement = GetRequirement(fragmentRequirements, idx);
            fragmentRegionEntries[idx] = new DenseFragmentMap<RequiredRegion>.Entry
            {
                HasValue = true,
                Value = requirement,
            };

            if (targetAccessEntries is not null && targetRequirements[idx].IsInitialized)
            {
                targetAccessEntries[idx] = new DenseFragmentMap<RequiredRegion>.Entry
                {
                    HasValue = true,
                    Value = targetRequirements[idx],
                };
                targetAccessCount++;
            }

            // A buffer budget can leave the working scale below the preview ceiling. Check nonempty
            // requirements before cache lookup so the diagnostic also covers cached contributions.
            if (checkWorkingScale && !isWorkingScaleClamped && !requirement.IsEmpty
                && !reference.EffectiveScale.IsUnbounded && reference.EffectiveScale.Value == options.MaxWorkingScale
                && HasFilterEffectWorkingScale(reference))
            {
                uncapped ??= new UncappedWorkingScaleResolver(options.OutputScale);
                isWorkingScaleClamped = uncapped.IsClamped(reference, requirement.ResolveWithin(reference.Bounds));
            }
        }

        RenderRequestId requestId = pass.RequestId;
        var fragmentRegions = new DenseFragmentMap<RequiredRegion>(
            requestId,
            fragmentRegionEntries,
            topologicalOrder.Length);
        IReadOnlyDictionary<RenderFragmentId, RequiredRegion> targetAccessRegions = targetAccessCount == 0
            ? DenseFragmentMap<RequiredRegion>.Empty
            : new DenseFragmentMap<RequiredRegion>(requestId, targetAccessEntries!, targetAccessCount);

        return new RegionAnalysis(
            measurement,
            finalCommitBounds,
            fragmentRegions,
            targetAccessRegions,
            metadata,
            backingTargetBackdropCaptures,
            isWorkingScaleClamped);
    }

    private static MetadataPass ResolveMetadataPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ImmutableArray<RenderFragmentReference> topologicalOrder = GetTopologicalOrder(
            roots,
            out RenderRequestId requestId,
            out int maxFragmentIndex);

        if (topologicalOrder.Length == 0)
        {
            return new MetadataPass(
                topologicalOrder,
                requestId,
                MaxFragmentIndex: 0,
                ReferencesById: [],
                BackingTargetBackdropCaptures: ImmutableHashSet<RenderFragmentId>.Empty,
                TargetDomains: [],
                Metadata: DenseFragmentMap<ResolvedFragmentMetadata>.Empty,
                Measurement: Measure(options, roots, queryBoundsByIndex: []),
                HasSymbolicMutation: false);
        }

        bool hasUnknownEffectBounds = false;
        var referencesById = new RenderFragmentReference?[maxFragmentIndex];
        for (int i = 0; i < topologicalOrder.Length; i++)
        {
            RenderFragmentReference reference = topologicalOrder[i];
            referencesById[GetIndex(reference)] = reference;
            hasUnknownEffectBounds |= reference.Kind == RenderFragmentKind.FilterEffectSegment
                && reference.BoundsRequirement == RenderFragmentBoundsRequirement.OwningTargetDomain;
        }

        ImmutableArray<TargetScopePlan> scopes = targetDependencies.Scopes;
        List<(RenderFragmentId FragmentId, TargetScopePlan Scope)>? captureScopes = ResolveCaptureScopes(
            targetDependencies,
            referencesById,
            scopes,
            out ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures);
        Rect?[] targetDomains = ResolveTargetDomains(
            roots,
            options.TargetDomain,
            maxFragmentIndex,
            captureScopes);
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> metadata = ResolveForwardMetadata(
            topologicalOrder,
            requestId,
            maxFragmentIndex,
            targetDomains,
            options,
            out Rect[] queryBounds,
            out bool hasSymbolicMutation);
        return new MetadataPass(
            topologicalOrder,
            requestId,
            maxFragmentIndex,
            referencesById,
            backingTargetBackdropCaptures,
            targetDomains,
            metadata,
            Measure(options, roots, queryBounds) with { HasUnknownEffectBounds = hasUnknownEffectBounds },
            hasSymbolicMutation);
    }

    internal readonly record struct MetadataPass(
        ImmutableArray<RenderFragmentReference> TopologicalOrder,
        RenderRequestId RequestId,
        int MaxFragmentIndex,
        RenderFragmentReference?[] ReferencesById,
        ImmutableHashSet<RenderFragmentId> BackingTargetBackdropCaptures,
        Rect?[] TargetDomains,
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> Metadata,
        RenderNodeMeasurement Measurement,
        bool HasSymbolicMutation);

    private static int[] BuildTokenProducerIndex(ImmutableArray<TargetDependencyStep> steps)
    {
        int maxToken = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            int tokenValue = steps[i].OutputToken.Value;
            if (tokenValue > maxToken)
                maxToken = tokenValue;
        }

        var producers = new int[maxToken + 1];
        Array.Fill(producers, -1);
        for (int i = 0; i < steps.Length; i++)
        {
            int tokenValue = steps[i].OutputToken.Value;
            if (producers[tokenValue] >= 0)
            {
                throw new InvalidOperationException(
                    "Multiple target-dependency steps produced the same output token.");
            }
            producers[tokenValue] = i;
        }

        return producers;
    }

    private static TargetScopePlan GetScope(
        ImmutableArray<TargetScopePlan> scopes,
        TargetScopeId id)
    {
        int index = id.Value - 1;
        if ((uint)index < (uint)scopes.Length && scopes[index].Id == id)
            return scopes[index];

        for (int i = 0; i < scopes.Length; i++)
        {
            if (scopes[i].Id == id)
                return scopes[i];
        }

        throw new KeyNotFoundException($"Target scope {id} was not found in the target dependency plan.");
    }

    private static bool PropagateFragmentRequirements(
        ImmutableArray<RenderFragmentReference> topologicalOrder,
        Rect?[] targetDomains,
        RequiredRegion[] fragmentRequirements,
        RequiredRegion[] targetRequirements,
        ref bool hasAnyTargetRequirement,
        ref bool hasAnyNonEmptyTargetRequirement)
    {
        bool changed = false;
        for (int index = topologicalOrder.Length - 1; index >= 0; index--)
        {
            RenderFragmentReference reference = topologicalOrder[index];
            int idx = GetIndex(reference);
            RequiredRegion requirement = GetRequirement(fragmentRequirements, idx);
            Rect? targetDomain = targetDomains[idx];

            RequiredRegion? targetRequirement = GetTargetAccessRequirement(
                reference,
                requirement,
                targetDomain);
            if (targetRequirement is { } target)
            {
                hasAnyTargetRequirement = true;
                if (!target.IsEmpty)
                    hasAnyNonEmptyTargetRequirement = true;
                changed |= UnionRequirement(targetRequirements, idx, target);
            }

            if (reference.Inputs.IsDefaultOrEmpty)
                continue;

            if (requirement.IsEmpty)
            {
                // The callback runs although nothing of the command is drawn, so an input it reads back is needed in full.
                if (reference.Payload is TargetCommandRenderFragmentPayload command)
                {
                    for (int inputIndex = 0; inputIndex < reference.Inputs.Length; inputIndex++)
                    {
                        changed |= UnionRequirement(
                            fragmentRequirements,
                            GetIndex(reference.Inputs[inputIndex]),
                            command.InputReadbacks[inputIndex].RequiresAnyReadback
                                ? RequiredRegion.Full
                                : RequiredRegion.Empty);
                    }
                }
                else
                {
                    for (int inputIndex = 0; inputIndex < reference.Inputs.Length; inputIndex++)
                    {
                        changed |= UnionRequirement(
                            fragmentRequirements,
                            GetIndex(reference.Inputs[inputIndex]),
                            RequiredRegion.Empty);
                    }
                }

                continue;
            }

            if (reference.Inputs.Length == 1
                && TryGetSingleInputRequirement(reference, requirement, targetDomain, out RequiredRegion singleInputReq))
            {
                changed |= UnionRequirement(
                    fragmentRequirements,
                    GetIndex(reference.Inputs[0]),
                    singleInputReq);
                continue;
            }

            ImmutableArray<RequiredRegion> inputRequirements = GetInputRequirements(
                reference,
                requirement,
                targetDomain);
            if (inputRequirements.Length != reference.Inputs.Length)
            {
                throw new InvalidOperationException(
                    "Region analysis must produce exactly one requirement per fragment input.");
            }

            for (int inputIndex = 0; inputIndex < reference.Inputs.Length; inputIndex++)
            {
                changed |= UnionRequirement(
                    fragmentRequirements,
                    GetIndex(reference.Inputs[inputIndex]),
                    inputRequirements[inputIndex]);
            }
        }

        return changed;
    }

    private static bool PropagateTargetTokenRequirements(
        TargetDependencyPlan plan,
        int[] tokenProducers,
        ImmutableArray<TargetScopePlan> scopes,
        RenderFragmentReference?[] referencesById,
        RequiredRegion[] targetRequirements,
        RequiredRegion[] fragmentRequirements,
        ref int[]? scopeAncestorScratch,
        ref int[]? destinationPathScratch)
    {
        bool changed = false;
        ImmutableArray<TargetDependencyStep> steps = plan.Steps;

        for (int stepIndex = 0; stepIndex < steps.Length; stepIndex++)
        {
            TargetDependencyStep consumer = steps[stepIndex];
            int consumerIdx = checked((int)consumer.FragmentId.Value - 1);
            RequiredRegion targetRequirement = targetRequirements[consumerIdx];
            if (!targetRequirement.IsInitialized || targetRequirement.IsEmpty)
                continue;

            TargetTokenId token = consumer.InputToken;
            TargetScopeId requirementScope = consumer.ScopeId;
            RequiredRegion requirement = targetRequirement;
            while ((uint)token.Value < (uint)tokenProducers.Length
                   && tokenProducers[token.Value] is int producerStepIndex and >= 0)
            {
                TargetDependencyStep producer = steps[producerStepIndex];
                int producerIdx = checked((int)producer.FragmentId.Value - 1);
                RenderFragmentReference producerReference = referencesById[producerIdx]!;
                TargetScopeId fragmentScope = ResolveFragmentOutputScope(
                    producerReference,
                    producer.ScopeId,
                    scopes);
                RequiredRegion fragmentRequirement = MapRequirementBetweenScopes(
                    requirement,
                    requirementScope,
                    fragmentScope,
                    scopes,
                    referencesById,
                    ref scopeAncestorScratch,
                    ref destinationPathScratch);

                if (producer.Kind != TargetDependencyKind.Capture)
                {
                    changed |= UnionRequirement(
                        fragmentRequirements,
                        producerIdx,
                        fragmentRequirement);
                }

                requirement = MapRequirementBetweenScopes(
                    requirement,
                    requirementScope,
                    producer.ScopeId,
                    scopes,
                    referencesById,
                    ref scopeAncestorScratch,
                    ref destinationPathScratch);
                requirementScope = producer.ScopeId;
                token = producer.InputToken;
            }
        }

        return changed;
    }

    private static TargetScopeId ResolveFragmentOutputScope(
        RenderFragmentReference reference,
        TargetScopeId executionScope,
        ImmutableArray<TargetScopePlan> scopes)
    {
        TargetScopePlan scope = GetScope(scopes, executionScope);
        return scope.OwnerFragmentId == reference.Id && scope.ParentId is { } parentId
            ? parentId
            : executionScope;
    }

    private static RequiredRegion MapRequirementBetweenScopes(
        RequiredRegion requirement,
        TargetScopeId sourceScopeId,
        TargetScopeId destinationScopeId,
        ImmutableArray<TargetScopePlan> scopes,
        RenderFragmentReference?[] referencesById,
        ref int[]? scopeAncestorScratch,
        ref int[]? destinationPathScratch)
    {
        if (requirement.IsEmpty || sourceScopeId == destinationScopeId)
            return requirement;

        TargetScopePlan sourceScope = GetScope(scopes, sourceScopeId);
        Rect mapped = requirement.IsFull
            ? requirement.Resolve(
                sourceScope.ResolvedDomain
                ?? throw new InvalidOperationException(
                    "A Full target-token requirement cannot cross an unresolved target scope."))
            : requirement.Value;

        // Fast path: source is a direct child of destination.
        if (sourceScope.ParentId == destinationScopeId)
            return RequiredRegion.Region(MapChildToParent(mapped, sourceScope, referencesById));

        TargetScopePlan destinationScope = GetScope(scopes, destinationScopeId);
        // Fast path: destination is a direct child of source.
        if (destinationScope.ParentId == sourceScopeId)
            return RequiredRegion.Region(MapParentToChild(mapped, destinationScope, referencesById));

        // Fast path: siblings sharing one parent.
        if (sourceScope.ParentId is { } sharedParent && sharedParent == destinationScope.ParentId)
        {
            mapped = MapChildToParent(mapped, sourceScope, referencesById);
            mapped = MapParentToChild(mapped, destinationScope, referencesById);
            return RequiredRegion.Region(mapped);
        }

        // General path: size dense scratch arrays once per analysis (scopes is invariant).
        if (scopeAncestorScratch is null || destinationPathScratch is null)
        {
            int maxScopeId = scopes.Length;
            for (int i = 0; i < scopes.Length; i++)
            {
                if (scopes[i].Id.Value > maxScopeId)
                    maxScopeId = scopes[i].Id.Value;
            }

            int requiredLength = maxScopeId + 1;
            scopeAncestorScratch ??= new int[requiredLength];
            destinationPathScratch ??= new int[requiredLength];
        }

        // Mark source ancestors using a cleared slice.
        int markedCount = 0;
        TargetScopeId? cursor = sourceScopeId;
        while (cursor is { } current)
        {
            scopeAncestorScratch[current.Value] = 1;
            markedCount++;
            cursor = GetScope(scopes, current).ParentId;
        }

        int destinationPathCount = 0;
        cursor = destinationScopeId;
        while (cursor is { } current && scopeAncestorScratch[current.Value] == 0)
        {
            destinationPathScratch[destinationPathCount++] = current.Value;
            cursor = GetScope(scopes, current).ParentId;
        }

        // Clear ancestor marks before potentially throwing or continuing.
        TargetScopeId? clearCursor = sourceScopeId;
        while (clearCursor is { } current && markedCount > 0)
        {
            scopeAncestorScratch[current.Value] = 0;
            markedCount--;
            clearCursor = GetScope(scopes, current).ParentId;
        }

        TargetScopeId commonAncestor = cursor
            ?? throw new InvalidOperationException(
                "Target-token scopes must belong to one rooted scope tree.");
        cursor = sourceScopeId;
        while (cursor != commonAncestor)
        {
            TargetScopePlan child = GetScope(scopes, cursor!.Value);
            mapped = MapChildToParent(mapped, child, referencesById);
            cursor = child.ParentId;
        }

        for (int index = destinationPathCount - 1; index >= 0; index--)
        {
            TargetScopePlan child = GetScope(scopes, new TargetScopeId(destinationPathScratch[index]));
            mapped = MapParentToChild(mapped, child, referencesById);
        }

        return RequiredRegion.Region(mapped);
    }

    private static Rect MapChildToParent(
        Rect requirement,
        TargetScopePlan child,
        RenderFragmentReference?[] referencesById)
    {
        Rect mapped = child.OwnerFragmentId is { } ownerId
                      && referencesById[checked((int)ownerId.Value - 1)]!.TryGetScopeBoundsContract(out RenderBoundsContract bounds)
            ? bounds.TransformBounds(requirement)
            : requirement;
        return mapped;
    }

    private static Rect MapParentToChild(
        Rect requirement,
        TargetScopePlan child,
        RenderFragmentReference?[] referencesById)
    {
        Rect mapped = child.OwnerFragmentId is { } ownerId
                      && referencesById[checked((int)ownerId.Value - 1)]!.TryGetScopeBoundsContract(out RenderBoundsContract bounds)
            ? bounds.GetRequiredInputBounds(requirement)
            : requirement;
        return child.ResolvedDomain is { } domain
            ? mapped.Intersect(domain)
            : mapped;
    }

    private static ImmutableArray<RenderFragmentReference> GetTopologicalOrder(
        IReadOnlyList<RenderFragmentReference> roots,
        out RenderRequestId requestId,
        out int maxFragmentIndex)
    {
        requestId = default;
        maxFragmentIndex = 0;
        if (roots.Count == 0)
            return [];

        for (int i = 0; i < roots.Count; i++)
        {
            RenderFragmentReference root = roots[i];
            ArgumentNullException.ThrowIfNull(root);
            RenderFragmentId id = GetId(root);
            if (i == 0)
                requestId = id.RequestId;
            int count = checked((int)id.Value);
            if (count > maxFragmentIndex)
                maxFragmentIndex = count;
        }

        var result = ImmutableArray.CreateBuilder<RenderFragmentReference>(maxFragmentIndex);
        var visited = new bool[maxFragmentIndex];
        int currentMax = maxFragmentIndex;
        for (int i = 0; i < roots.Count; i++)
            Visit(roots[i], ref visited, ref currentMax, result);

        maxFragmentIndex = currentMax;
        return result.ToImmutable();

        static void Visit(
            RenderFragmentReference reference,
            ref bool[] visited,
            ref int maxIndex,
            ImmutableArray<RenderFragmentReference>.Builder result)
        {
            int idx = GetIndex(reference);
            if (idx >= visited.Length)
            {
                Array.Resize(ref visited, idx + 1);
            }
            if (idx + 1 > maxIndex)
                maxIndex = idx + 1;

            if (visited[idx])
                return;
            visited[idx] = true;

            ImmutableArray<RenderFragmentReference> inputs = reference.Inputs;
            for (int i = 0; i < inputs.Length; i++)
                Visit(inputs[i], ref visited, ref maxIndex, result);

            result.Add(reference);
        }
    }

    private static RenderFragmentId GetId(RenderFragmentReference reference)
        => reference.Id
           ?? throw new InvalidOperationException(
               "Region analysis requires every fragment to be committed to the request graph.");

    private static int GetIndex(RenderFragmentReference reference)
        => checked((int)GetId(reference).Value - 1);
}
