using System.Collections.Immutable;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed class RenderRequestCompiler
{
    private readonly StructuralPlanCache? _structuralPlanCache;
    private readonly RenderCacheResolutionContext? _renderCacheContext;
    private readonly IRenderCacheLookup? _renderCacheLookup;

    /// <summary>
    /// Counts the region requirement propagation passes this compiler drove, so a test can pin how
    /// many region analyses one request pays for.
    /// </summary>
    internal int RegionAnalysisCount { get; private set; }

    /// <summary>
    /// Counts forward metadata resolution passes (initial measurement plus any re-analysis after
    /// symbolic metadata mutation), so tests can verify concrete requests reuse the initial pass.
    /// </summary>
    internal int ForwardMetadataPassCount { get; private set; }

    public RenderRequestCompiler(
        StructuralPlanCache? structuralPlanCache = null,
        RenderCacheResolutionContext? renderCacheContext = null,
        IRenderCacheLookup? renderCacheLookup = null
    )
    {
        _structuralPlanCache = structuralPlanCache;
        _renderCacheContext = renderCacheContext;
        _renderCacheLookup = renderCacheLookup;
    }

    public RenderNodeMeasurement ResolveMetadata(RenderRequest request, RecordedRenderGraph graph)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(graph);
        try
        {
            var resolved = new Dictionary<RenderRequest, ResolvedMetadataEntry>(ReferenceEqualityComparer.Instance);
            ResolveMetadataFamily(request, graph, resolved);
            if (request.Options.Purpose is RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest)
                CompleteMetadataFamily(request, graph);
            return resolved[request].Measurement;
        }
        catch (Exception ex)
        {
            FailFamily(request, graph, ex);
            throw;
        }
    }

    internal CompiledRenderRequest Compile(
        RenderRequest request,
        RecordedRenderGraph graph,
        SkslBackendBudget shaderBudget
    )
    {
        _ = TryCompileIfMeasurementMatches(
            request,
            graph,
            shaderBudget,
            static _ => true,
            out _,
            out CompiledRenderRequest? compiled
        );
        return compiled!;
    }

    internal bool TryCompileIfMeasurementMatches(
        RenderRequest request,
        RecordedRenderGraph graph,
        SkslBackendBudget shaderBudget,
        Func<RenderNodeMeasurement, bool> shouldCompile,
        out RenderNodeMeasurement measurement,
        out CompiledRenderRequest? compiled
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(shaderBudget);
        ArgumentNullException.ThrowIfNull(shouldCompile);
        try
        {
            var resolved = new Dictionary<RenderRequest, ResolvedMetadataEntry>(ReferenceEqualityComparer.Instance);
            ResolveMetadataFamily(request, graph, resolved);
            measurement = resolved[request].Measurement;
            if (!shouldCompile(measurement))
            {
                compiled = null;
                return false;
            }

            compiled = CompileFamilyAndRetainSlots(request, graph, resolved, shaderBudget);
            return true;
        }
        catch (Exception ex)
        {
            FailFamily(request, graph, ex);
            throw;
        }
    }

    private CompiledRenderRequest CompileFamilyAndRetainSlots(
        RenderRequest request,
        RecordedRenderGraph graph,
        IReadOnlyDictionary<RenderRequest, ResolvedMetadataEntry> resolved,
        SkslBackendBudget shaderBudget
    )
    {
        int nextStructuralPlanSlot = 0;
        CompiledRenderRequest compiled = CompileFamily(
            request,
            graph,
            resolved,
            shaderBudget,
            ref nextStructuralPlanSlot
        );
        _structuralPlanCache?.RetainFamilySlots(nextStructuralPlanSlot);
        return compiled;
    }

    private void ResolveMetadataFamily(
        RenderRequest request,
        RecordedRenderGraph graph,
        IDictionary<RenderRequest, ResolvedMetadataEntry> resolved
    )
    {
        foreach (RecordedNestedRenderRequest nested in graph.NestedRequests)
            ResolveMetadataFamily(nested.Request, nested.Graph, resolved);

        if (request.State != RenderRequestState.Recorded)
        {
            throw new InvalidOperationException(
                "Render-request metadata can be resolved only after recording completes."
            );
        }

        request.TransitionTo(RenderRequestState.TargetDependenciesLowered);
        ResolvedMetadataEntry entry = MeasureRoots(request, graph);
        request.TransitionTo(RenderRequestState.MetadataResolved);
        resolved.Add(request, entry);
    }

    private ResolvedMetadataEntry MeasureRoots(RenderRequest request, RecordedRenderGraph graph)
    {
        ImmutableArray<RenderFragmentReference> roots = ResolveRoots(graph);
        // Before anything reads a scope's transform: lowering, region analysis and execution all have to see
        // the one matrix an ambient-composed scope resolves to, not the provisional one recording stored.
        AmbientScopeTransformResolver.Resolve(roots);
        TargetDependencyPlan targetDependencies = TargetDependencyLowerer.Lower(roots, request.Options.TargetDomain);
        ForwardMetadataPassCount++;
        RegionAnalyzer.MetadataPass pass = new RegionAnalyzer().ResolveMeasurementPass(
            request.Options,
            roots,
            targetDependencies
        );
        return new ResolvedMetadataEntry(roots, targetDependencies, pass);
    }

    private CompiledRenderRequest CompileFamily(
        RenderRequest request,
        RecordedRenderGraph graph,
        IReadOnlyDictionary<RenderRequest, ResolvedMetadataEntry> resolved,
        SkslBackendBudget shaderBudget,
        ref int nextStructuralPlanSlot
    )
    {
        if (request.State != RenderRequestState.MetadataResolved)
        {
            throw new InvalidOperationException("A render request can be compiled only after metadata resolution.");
        }

        ResolvedMetadataEntry entry = resolved[request];
        ImmutableArray<RenderFragmentReference> roots = entry.Roots;
        TargetDependencyPlan targetDependencies;
        RegionAnalysis regions;
        RegionAnalysisCount++;
        if (entry.Pass.HasSymbolicMutation)
        {
            // Metadata resolution mutated symbolic fragment bounds/scale used by target-scope lowering.
            // Re-lower here so the final plan uses those resolved owning domains.
            targetDependencies = TargetDependencyLowerer.Lower(roots, request.Options.TargetDomain);
            ForwardMetadataPassCount++;
            regions = new RegionAnalyzer().Analyze(request.Options, roots, targetDependencies);
            if (regions.Measurement != entry.Measurement)
            {
                throw new InvalidOperationException("The supplied metadata does not match graph-wide region analysis.");
            }
        }
        else
        {
            // No symbolic metadata changed during the first pass, so the lowered plan and forward metadata
            // remain identical and can feed region propagation directly.
            targetDependencies = entry.TargetDependencies;
            regions = new RegionAnalyzer().AnalyzeFromMetadataPass(
                request.Options,
                roots,
                targetDependencies,
                entry.Pass
            );
        }

        request.TransitionTo(RenderRequestState.RegionsResolved);
        RenderCacheResolutionContext cacheContext = _renderCacheContext
            ?? new RenderCacheResolutionContext(
                RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
                new RenderCacheDeviceContextIdentity(request, request),
                allowPersistentLookup: false,
                allowCapturePublication: false
            );
        IReadOnlySet<RenderFragmentReference> depthRequiredFragments = ComputeDepthRequiredFragments(graph);
        RenderCachePlanningResult cachePlanning = new RenderCacheResolver().Resolve(
            request,
            graph,
            regions,
            roots,
            cacheContext,
            _renderCacheLookup,
            depthRequiredFragments
        );
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands =
            cachePlanning.MaterializationDemands;
        IReadOnlySet<RenderFragmentReference> previewDropEligibleMaterializations =
            cachePlanning.PreviewDropEligibleMaterializations;
        RenderCacheResolution cacheResolution = cachePlanning.Resolution;
        request.TransitionTo(RenderRequestState.CachesResolved);
        // All family metadata is already resolved. Assign and populate the parent's slot before
        // its descendants so adding or removing a nested request cannot shift its ancestors' plans.
        int structuralPlanSlot = nextStructuralPlanSlot++;
        ExecutionIslandPlan executionPlan;
        if (_structuralPlanCache is not null)
        {
            var planning = (
                Graph: graph,
                Roots: roots,
                CacheResolution: cacheResolution,
                FusionMode: request.Options.FusionMode,
                ShaderBudget: shaderBudget
            );
            executionPlan = _structuralPlanCache.GetOrCompile(
                request.Options.PlanIdentity,
                graph,
                shaderBudget,
                cacheResolution,
                planning,
                static state =>
                    new ExecutionIslandPlanner().Plan(
                        state.Graph,
                        state.Roots,
                        state.CacheResolution,
                        state.FusionMode,
                        state.ShaderBudget
                    ),
                familySlot: structuralPlanSlot
            );
        }
        else
        {
            executionPlan = new ExecutionIslandPlanner().Plan(
                graph,
                roots,
                cacheResolution,
                request.Options.FusionMode,
                shaderBudget
            );
        }

        request.TransitionTo(RenderRequestState.Planned);
        var nested = ImmutableArray.CreateBuilder<CompiledRenderRequest>(graph.NestedRequests.Length);
        foreach (RecordedNestedRenderRequest recordedNested in graph.NestedRequests)
        {
            nested.Add(
                CompileFamily(
                    recordedNested.Request,
                    recordedNested.Graph,
                    resolved,
                    shaderBudget,
                    ref nextStructuralPlanSlot
                )
            );
        }

        return new CompiledRenderRequest(
            request,
            graph,
            regions,
            roots,
            materializationDemands,
            previewDropEligibleMaterializations,
            targetDependencies,
            cacheResolution,
            executionPlan,
            nested.MoveToImmutable(),
            depthRequiredFragments
        );
    }

    private static IReadOnlySet<RenderFragmentReference> ComputeDepthRequiredFragments(RecordedRenderGraph graph)
    {
        ImmutableArray<RenderFragmentReference> fragments = graph.Fragments;
        HashSet<RenderFragmentReference>? required = null;
        for (int i = fragments.Length - 1; i >= 0; i--)
        {
            RenderFragmentReference fragment = fragments[i];
            if (fragment.RequestsDepth)
            {
                if (fragment.Inputs.Length > 0 && fragment.Inputs[0].DepthMetadata.HasValue)
                    (required ??= new(ReferenceEqualityComparer.Instance)).Add(fragment.Inputs[0]);
            }

            if (required is not null && required.Contains(fragment))
            {
                foreach (RenderFragmentReference input in fragment.Inputs)
                {
                    if (input.DepthMetadata.HasValue)
                        required.Add(input);
                }
            }
        }

        return required ?? (IReadOnlySet<RenderFragmentReference>)s_emptyDepthRequired;
    }

    private static readonly HashSet<RenderFragmentReference> s_emptyDepthRequired = new(
        ReferenceEqualityComparer.Instance
    );

    private readonly record struct ResolvedMetadataEntry(
        ImmutableArray<RenderFragmentReference> Roots,
        TargetDependencyPlan TargetDependencies,
        RegionAnalyzer.MetadataPass Pass
    )
    {
        public RenderNodeMeasurement Measurement => Pass.Measurement;
    }

    internal static ImmutableArray<RenderFragmentReference> ResolveRoots(RecordedRenderGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (graph.PublicationRoots.IsDefaultOrEmpty)
            return [];

        var roots = ImmutableArray.CreateBuilder<RenderFragmentReference>(graph.PublicationRoots.Length);
        foreach (RenderFragmentId id in graph.PublicationRoots)
            roots.Add(graph.GetFragment(id));

        return roots.MoveToImmutable();
    }

    private static void CompleteMetadataFamily(RenderRequest root, RecordedRenderGraph graph)
    {
        foreach (RenderRequest request in EnumerateFamilyDepthFirst(root, graph))
            request.CompleteMetadataOnly();
    }

    private static void FailFamily(RenderRequest root, RecordedRenderGraph graph, Exception exception)
    {
        RenderRequestOwner owner = root.Options.Owner;
        if (owner.PrimaryFailure is null)
            owner.RecordPrimaryFailure(exception);
        owner.Cleanup();

        foreach (RenderRequest request in EnumerateFamilyDepthFirst(root, graph))
            request.FailFamilyMember();
    }

    private static IEnumerable<RenderRequest> EnumerateFamilyDepthFirst(RenderRequest root, RecordedRenderGraph graph)
    {
        foreach (RecordedNestedRenderRequest nested in graph.NestedRequests)
        {
            foreach (RenderRequest request in EnumerateFamilyDepthFirst(nested.Request, nested.Graph))
                yield return request;
        }

        yield return root;
    }
}
