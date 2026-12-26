using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private readonly RenderTargetLeaseSession _targets;
    private readonly ProgramCache<CachedSkRuntimeEffect>? _programCache;
    private readonly ProgramCache<GLSLFilterPipeline>? _spirvProgramCache;
    private readonly ProgramCache<ShaderGraphPipeline>? _graphProgramCache;
    private readonly ShaderGraphImagePool? _shaderGraphImages;
    private readonly RenderProgramCaches? _familyProgramCaches;
    private readonly ShaderBackendPreference _shaderBackendPreference;
    private readonly CancellationToken _cancellationToken;

    public RenderExecutionStatistics Statistics { get; private set; }

    internal static Rect GetDirectFilterLayerBounds(Rect replayedInputBounds, Rect? materializedRasterBounds = null) =>
        materializedRasterBounds ?? replayedInputBounds;

    public RenderRequestExecutor(
        RenderTargetLeaseSession targets,
        ProgramCache<CachedSkRuntimeEffect>? programCache = null,
        ProgramCache<GLSLFilterPipeline>? spirvProgramCache = null,
        ShaderBackendPreference shaderBackendPreference = ShaderBackendPreference.Auto,
        ProgramCache<ShaderGraphPipeline>? graphProgramCache = null,
        CancellationToken cancellationToken = default,
        ShaderGraphImagePool? shaderGraphImages = null
    )
    {
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _programCache = programCache;
        _spirvProgramCache = spirvProgramCache;
        _graphProgramCache = graphProgramCache;
        _shaderGraphImages = shaderGraphImages;
        _cancellationToken = cancellationToken;
        if (!Enum.IsDefined(shaderBackendPreference))
            throw new ArgumentOutOfRangeException(nameof(shaderBackendPreference));
        _shaderBackendPreference = shaderBackendPreference;
    }

    public RenderRequestExecutor(
        RenderTargetLeaseSession targets,
        RenderProgramCaches programCaches,
        ShaderBackendPreference shaderBackendPreference = ShaderBackendPreference.Auto,
        CancellationToken cancellationToken = default
    )
        : this(
            targets,
            programCaches.Sksl,
            programCaches.Spirv,
            shaderBackendPreference,
            programCaches.ShaderGraph,
            cancellationToken,
            programCaches.ShaderGraphImages
        )
    {
        _familyProgramCaches = programCaches;
    }

    public void Execute(
        CompiledRenderRequest request,
        ImmediateCanvas destination,
        Action? finalizeOutput = null,
        Rect? replayBounds = null,
        Action? finalizeExternalResources = null
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(destination);
        ObjectDisposedException.ThrowIf(request.IsDisposed, request);
        ObjectDisposedException.ThrowIf(destination.IsDisposed, destination);
        ValidateFamilyForExecution(request);
        _dependencies.Clear();
        _activeDependencies.Clear();
        _dynamicRootAcquisitions = 0;

        ProgramCache<CachedSkRuntimeEffect>? localProgramCache = _programCache is null
            ? SkRuntimeEffectProgramCache.Create()
            : null;
        ProgramCache<GLSLFilterPipeline>? localSpirvProgramCache = _spirvProgramCache is null
            ? SpirvShaderProgramCache.Create()
            : null;
        ProgramCache<ShaderGraphPipeline>? localGraphProgramCache = _graphProgramCache is null
            ? ShaderGraphPipeline.CreateCache()
            : null;
        // Borrows the executor's caches; only the local ones are disposed below.
        var familyProgramCaches = _familyProgramCaches
            ?? new RenderProgramCaches(
                _programCache ?? localProgramCache!,
                _spirvProgramCache ?? localSpirvProgramCache!,
                _graphProgramCache ?? localGraphProgramCache!,
                _shaderGraphImages
            );
        var frames = new List<RenderRequestExecutionState>();
        var cleanupFailures = new List<Exception>();
        ExceptionDispatchInfo? primaryFailure = null;
        int nestedRootAcquisitions = 0;
        bool nestedPreviewDropObserved = false;
        RenderRequestOwner owner = request.Request.Options.Owner;
        try
        {
            ExecuteFamily(
                request,
                destination,
                replayBounds ?? request.SelectedOutputBounds,
                finalizeOutput,
                familyProgramCaches,
                frames,
                cleanupFailures,
                ref nestedRootAcquisitions,
                ref nestedPreviewDropObserved
            );
        }
        catch (FamilyExecutionException ex)
        {
            primaryFailure = ex.Failure;
        }
        catch (Exception ex)
        {
            primaryFailure = ExceptionDispatchInfo.Capture(ex);
        }

        RunExternalFinalizer(finalizeExternalResources, owner, cleanupFailures, ref primaryFailure);
        DisposeLocalProgramCache(localProgramCache, cleanupFailures);
        DisposeLocalProgramCache(localSpirvProgramCache, cleanupFailures);
        DisposeLocalProgramCache(localGraphProgramCache, cleanupFailures);

        if (primaryFailure is null && cleanupFailures.Count != 0)
        {
            primaryFailure = ExceptionDispatchInfo.Capture(cleanupFailures[0]);
        }

        if (primaryFailure is not null)
            RejectNestedBindings(request);

        DrainOwnerCleanup(owner, cleanupFailures, ref primaryFailure);

        try
        {
            _targets.ThrowIfCleanupFailed();
        }
        catch (Exception ex)
        {
            RecordCleanupFailure(cleanupFailures, ref primaryFailure, ex);
        }

        PublishFamilyOutputs(frames, cleanupFailures, ref primaryFailure);
        RejectUnpublishedCaptures(frames, cleanupFailures, ref primaryFailure);

        Statistics = AggregateStatistics(frames, nestedRootAcquisitions + _dynamicRootAcquisitions);
        _dependencies.Clear();
        _activeDependencies.Clear();

        if (primaryFailure is not null)
        {
            EnsureOwnerPrimary(request.Request.Options.Owner, primaryFailure.SourceException);
            RecordAdditionalFailures(request.Request.Options.Owner, cleanupFailures);
            FailFamily(request);
            primaryFailure.Throw();
        }

        CompleteFamily(request);
    }

    private static void RunExternalFinalizer(
        Action? finalizeExternalResources,
        RenderRequestOwner owner,
        List<Exception> cleanupFailures,
        ref ExceptionDispatchInfo? primaryFailure
    )
    {
        if (finalizeExternalResources is not null)
        {
            try
            {
                finalizeExternalResources();
            }
            catch (Exception ex)
            {
                EnsureOwnerPrimary(owner, primaryFailure?.SourceException);
                IEnumerable<Exception> externalCleanupFailures = ex is AggregateException aggregate
                    ? aggregate.Flatten().InnerExceptions
                    : [ex];
                Exception? firstExternalCleanupFailure = null;
                foreach (Exception failure in externalCleanupFailures)
                {
                    firstExternalCleanupFailure ??= failure;
                    bool alreadyRecorded = cleanupFailures.Any(existing => ReferenceEquals(existing, failure));
                    CleanupFailures.Append(cleanupFailures, failure);
                    if (!alreadyRecorded)
                        owner.RecordCleanupFailure(failure);
                }

                if (primaryFailure is null && firstExternalCleanupFailure is not null)
                {
                    primaryFailure = ExceptionDispatchInfo.Capture(firstExternalCleanupFailure);
                }
            }
        }
    }

    private static void DisposeLocalProgramCache<TProgram>(
        ProgramCache<TProgram>? localProgramCache,
        List<Exception> cleanupFailures
    )
        where TProgram : class, IDisposable
    {
        if (localProgramCache is not null)
        {
            try
            {
                localProgramCache.Dispose();
            }
            catch (Exception ex)
            {
                CleanupFailures.Append(cleanupFailures, ex);
            }
        }
    }

    private static void DrainOwnerCleanup(
        RenderRequestOwner owner,
        List<Exception> cleanupFailures,
        ref ExceptionDispatchInfo? primaryFailure
    )
    {
        EnsureOwnerPrimary(owner, primaryFailure?.SourceException);
        int ownerCleanupStart = owner.CleanupFailures.Length;
        owner.Cleanup();
        ImmutableArray<Exception> ownerCleanupFailures = owner.CleanupFailures;
        for (int index = ownerCleanupStart; index < ownerCleanupFailures.Length; index++)
        {
            Exception failure = ownerCleanupFailures[index];
            cleanupFailures.Add(failure);
            if (primaryFailure is null)
            {
                primaryFailure = ExceptionDispatchInfo.Capture(failure);
            }
        }
    }

    private static void PublishFamilyOutputs(
        List<RenderRequestExecutionState> frames,
        List<Exception> cleanupFailures,
        ref ExceptionDispatchInfo? primaryFailure
    )
    {
        if (primaryFailure is null)
        {
            try
            {
                foreach (RenderRequestExecutionState state in frames)
                    state.PublishBuiltInBackdropCaptures();
            }
            catch (Exception ex)
            {
                primaryFailure = ExceptionDispatchInfo.Capture(ex);
            }
        }

        if (primaryFailure is null)
        {
            try
            {
                IReadOnlyList<Exception> publicationCleanupFailures = PublishCacheCapturesAtomically(frames);
                foreach (Exception failure in publicationCleanupFailures)
                {
                    cleanupFailures.Add(failure);
                }
                if (publicationCleanupFailures.Count != 0)
                {
                    primaryFailure = ExceptionDispatchInfo.Capture(publicationCleanupFailures[0]);
                }
            }
            catch (FamilyCachePublicationException ex)
            {
                foreach (Exception cleanupFailure in ex.CleanupFailures)
                    CleanupFailures.Append(cleanupFailures, cleanupFailure);
                primaryFailure = ex.Failure;
            }
            catch (Exception ex)
            {
                primaryFailure = ExceptionDispatchInfo.Capture(ex);
            }
        }
    }

    private static void RejectUnpublishedCaptures(
        List<RenderRequestExecutionState> frames,
        List<Exception> cleanupFailures,
        ref ExceptionDispatchInfo? primaryFailure
    )
    {
        foreach (RenderRequestExecutionState state in frames)
        {
            // Disposing rejects the cache and backdrop captures still staged, each even when the other fails.
            try
            {
                state.Dispose();
            }
            catch (Exception ex)
            {
                RecordCleanupFailure(cleanupFailures, ref primaryFailure, ex);
            }
        }
    }

    /// <summary>
    /// Records one teardown failure, and promotes it to the primary failure when nothing has failed yet.
    /// </summary>
    /// <remarks>
    /// An aggregate is recorded as the whole set of leaves it carries, but only one exception can be
    /// rethrown as the primary, so the promotion takes the first leaf while the record keeps them all.
    /// </remarks>
    private static void RecordCleanupFailure(
        ICollection<Exception> cleanupFailures,
        ref ExceptionDispatchInfo? primaryFailure,
        Exception exception
    )
    {
        CleanupFailures.Append(cleanupFailures, exception);
        primaryFailure ??= ExceptionDispatchInfo.Capture(
            exception is AggregateException aggregate ? aggregate.Flatten().InnerExceptions[0] : exception
        );
    }

    private sealed partial class RenderRequestExecutionState : IDisposable
    {
        private readonly CancellationToken _cancellationToken;
        private readonly Func<RenderNode, object?, object, Rect, float, RenderTargetImageLease> _renderDependency;
        private readonly RenderRequestOptions _options;
        private readonly RecordedRenderGraph _graph;
        private readonly ExecutionIslandPlan _executionPlan;
        private readonly ExecutionIslandExecutionLedger _executionLedger;
        private readonly RegionAnalysis _regions;
        private readonly ResourcePlanUseTracker _resourceUses;
        private readonly RenderCacheResolution _cacheResolution;
        private readonly IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> _materializationDemands;
        private readonly IReadOnlySet<RenderFragmentReference> _previewDropEligibleMaterializations;
        private readonly IReadOnlySet<RenderFragmentReference> _depthRequiredFragments;
        private readonly RenderTargetLeaseSession _targets;
        private readonly RenderCacheDeviceContextIdentity _programCacheContext;
        private readonly RenderProgramCaches _programCaches;
        private readonly ShaderBackendPreference _shaderBackendPreference;
        private readonly DrawableBrushMaterializer _drawableBrushMaterializer;
        private Dictionary<RenderFragmentId, Rect>? _resolvedExecutionDomains;
        private Dictionary<RenderFragmentReference, bool>? _ownTargetReaders;
        private readonly Dictionary<RenderFragmentReference, IReadOnlyList<MaterializedRenderValue>> _values = new(
            ReferenceEqualityComparer.Instance
        );
        private readonly HashSet<MaterializedRenderValue> _ownedValues = new(ReferenceEqualityComparer.Instance);
        private HashSet<MaterializedRenderValue>? _cacheCaptureValues;
        private readonly Dictionary<MaterializedRenderValue, int> _valueReferences = new(
            ReferenceEqualityComparer.Instance
        );
        private static readonly IReadOnlyList<MaterializedRenderValue> s_suppressedCacheCapture = [];
        private readonly IReadOnlyList<MaterializedRenderValue>?[] _cacheCaptures;
        private List<(IBuiltInBackdropCaptureSink Sink, MaterializedRenderValue Value)>? _backdropCaptures;
        private List<PendingBackdropPublication>? _pendingBackdropPublications;
        private List<ImmediateCanvas>? _backdropSources;

        // Execution views share their source's canvas, so exclusions follow the drawing surface.
        private HashSet<SKCanvas>? _excludedBackdropSources;
        private int _shaderRunExecutions;
        private int _shaderStageExecutions;
        private int _fusedShaderRunExecutions;
        private int _spirvShaderRunExecutions;
        private int _intermediateTargetAcquisitions;
        private int _programCacheHits;
        private int _synchronizations;
        private int _replayDepth;
        private bool _previewAllocationDropObserved;
        private Vector _activeDeviceGridOffset;
        private bool _deviceGridPhaseNormalized;

        public RenderRequestExecutionState(
            RenderRequestOptions options,
            RecordedRenderGraph graph,
            ExecutionIslandPlan executionPlan,
            TargetDependencyPlan targetDependencies,
            RegionAnalysis regions,
            ImmutableArray<RenderFragmentReference> roots,
            IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
            IReadOnlySet<RenderFragmentReference> previewDropEligibleMaterializations,
            IReadOnlySet<RenderFragmentReference> depthRequiredFragments,
            RenderCacheResolution cacheResolution,
            RenderTargetLeaseSession targets,
            RenderProgramCaches programCaches,
            ShaderBackendPreference shaderBackendPreference,
            CancellationToken cancellationToken,
            Func<RenderNode, object?, object, Rect, float, RenderTargetImageLease> renderDependency
        )
        {
            _renderDependency = renderDependency;
            _cancellationToken = cancellationToken;
            _options = options;
            _graph = graph ?? throw new ArgumentNullException(nameof(graph));
            _executionPlan = executionPlan;
            _executionLedger = executionPlan.CreateExecutionLedger(graph);
            _regions = regions;
            _resourceUses = ResourcePlanUseTracker.Create(roots, cacheResolution, graph.Fragments.Length);
            _cacheResolution = cacheResolution;
            _materializationDemands = materializationDemands
                ?? throw new ArgumentNullException(nameof(materializationDemands));
            _previewDropEligibleMaterializations = previewDropEligibleMaterializations
                ?? throw new ArgumentNullException(nameof(previewDropEligibleMaterializations));
            _depthRequiredFragments = depthRequiredFragments
                ?? throw new ArgumentNullException(nameof(depthRequiredFragments));
            _targets = targets;
            _programCacheContext = targets.ProgramCacheDeviceContextIdentity;
            _programCaches = programCaches;
            _shaderBackendPreference = shaderBackendPreference;
            _drawableBrushMaterializer = MaterializeDrawableBrush;
            _cacheCaptures =
                cacheResolution.MissCaptureCount == 0
                    ? []
                    : new IReadOnlyList<MaterializedRenderValue>?[cacheResolution.Decisions.Length];

            ImmutableArray<TargetScopePlan> scopes = targetDependencies.Scopes;
            for (int index = 0; index < scopes.Length; index++)
            {
                TargetScopePlan scope = scopes[index];
                if (scope.Id.Value != index + 1)
                {
                    throw new InvalidOperationException("Target-scope IDs must be dense and match their plan order.");
                }
                if (scope.OwnerFragmentId is not { } owner)
                    continue;

                RenderFragmentReference fragment = graph.GetFragment(owner);
                if (
                    scope.ResolvedDomain is { } domain
                    && fragment.Payload is TargetLayerScopeRenderFragmentPayload { Region.Kind: TargetRegionKind.Full }
                )
                {
                    AddResolvedDomain(ref _resolvedExecutionDomains, owner, domain);
                }
                if (
                    fragment.Kind == RenderFragmentKind.TargetScope
                    && scope.ParentId is { } parentId
                    && GetScope(scopes, parentId).ResolvedDomain is { } parentDomain
                )
                {
                    AddResolvedDomain(ref _resolvedExecutionDomains, owner, parentDomain);
                }
            }

            foreach (TargetDependencyStep step in targetDependencies.Steps)
            {
                RenderFragmentReference fragment = graph.GetFragment(step.FragmentId);
                if (
                    fragment.Payload
                        is TargetCommandRenderFragmentPayload { Description.AffectedRegion.Kind: TargetRegionKind.Full }
                    && GetScope(scopes, step.ScopeId).ResolvedDomain is { } domain
                )
                {
                    AddResolvedDomain(ref _resolvedExecutionDomains, step.FragmentId, domain);
                }
            }
        }

        /// <summary>
        /// Records that a nested subtree this request depends on was dropped for want of a target, so the
        /// request's degraded output is never published into the render cache.
        /// </summary>
        public void MarkPreviewAllocationDropped() => _previewAllocationDropObserved = true;

        /// <summary>
        /// Whether anything this request rendered was dropped for want of a target, which makes its output
        /// incomplete and therefore unfit for anything that outlives the frame.
        /// </summary>
        /// <remarks>
        /// The lease session is consulted alongside this request's own observation because the paths that
        /// allocate their own surfaces - tile-brush intermediates, custom-effect targets, effect flush
        /// buffers - degrade without ever taking a lease, and a frame missing their pixels is exactly as
        /// unfit for a cache as one whose materialization failed.
        /// </remarks>
        public bool PreviewAllocationDropObserved => _previewAllocationDropObserved || _targets.ContentDropObserved;

        public void Replay(RenderFragmentReference fragment, ImmediateCanvas destination) =>
            Replay(fragment, destination, ResolveCallerScale(destination));

        /// <summary>
        /// Replays <paramref name="fragment"/> onto <paramref name="destination"/> for a caller that asks
        /// <paramref name="callerScale"/> of it.
        /// </summary>
        /// <remarks>
        /// The caller scale is the density this replay demands of an unbounded fragment, in the fragment's own space;
        /// <see cref="RenderScopeTransformSpace.InputLogical"/> scopes carry it backwards exactly as the demand
        /// resolver did.
        /// </remarks>
        private void Replay(RenderFragmentReference fragment, ImmediateCanvas destination, EffectiveScale callerScale)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _replayDepth++;
            try
            {
                ReplayCore(fragment, destination, callerScale);
                CompleteFragmentUse(fragment);
            }
            catch (PreviewAllocationDropException) when (_replayDepth == 1)
            {
                _previewAllocationDropObserved = true;
                _executionLedger.AbandonActive();
                CompleteFragmentUse(fragment);
            }
            finally
            {
                _replayDepth--;
            }
        }

        /// <summary>
        /// The scale a replay onto <paramref name="destination"/> asks of an unbounded fragment when nothing
        /// between them remaps the input's logical space.
        /// </summary>
        private EffectiveScale ResolveCallerScale(ImmediateCanvas destination) => BoundCallerScale(destination.Density);

        /// <summary>
        /// Carries the scale a scope is replayed at back to the input it replays, in the input's own logical
        /// space, bounded by the request ceiling at this step exactly as the demand resolver bounds it.
        /// </summary>
        private EffectiveScale ResolveScopeInputCallerScale(RenderScaleContract scale, EffectiveScale callerScale) =>
            BoundCallerScale(scale.MapOutputDemandToInput(callerScale).Value);

        /// <summary>
        /// Carries the scale an operation is materialized at back to one of its inputs through the operation's
        /// declared <see cref="RenderInputDemandContract"/>, the step the demand resolver takes for a Shader, a
        /// Geometry, or a many-input opaque operation.
        /// </summary>
        private EffectiveScale ResolveInputCallerScale(
            RenderInputDemandContract inputDemand,
            int inputIndex,
            EffectiveScale outputScale
        ) =>
            inputDemand.IsUnchanged
                ? outputScale
                : BoundCallerScale(inputDemand.Resolve(inputIndex, outputScale).Value);

        /// <summary>
        /// Carries the scale an opaque operation is materialized at back to one of its inputs: a map through its
        /// scale contract, a combine or expand through its per-input demand contract, a source has no inputs.
        /// </summary>
        private EffectiveScale ResolveOpaqueInputCallerScale(
            RenderFragmentReference fragment,
            OpaqueRenderDescription description,
            int inputIndex,
            EffectiveScale outputScale
        ) =>
            fragment.Kind switch
            {
                RenderFragmentKind.OpaqueMap => ResolveScopeInputCallerScale(description.Scale, outputScale),
                RenderFragmentKind.OpaqueCombine or RenderFragmentKind.OpaqueExpand => ResolveInputCallerScale(
                    description.InputDemand,
                    inputIndex,
                    outputScale
                ),
                _ => outputScale,
            };

        /// <summary>
        /// Carries the scale a compiled shader run is materialized at back to the run's input, stage by stage
        /// from the output, restarting from any stage that already has a concrete scale of its own.
        /// </summary>
        private EffectiveScale ResolveShaderRunInputCallerScale(CompiledShaderRun run, EffectiveScale outputScale)
        {
            EffectiveScale scale = outputScale;
            for (int stageIndex = run.StageFragmentIndices.Length - 1; stageIndex >= 0; stageIndex--)
            {
                RenderFragmentReference stage = run.GetStage(_graph, stageIndex);
                if (!stage.EffectiveScale.IsUnbounded)
                    scale = stage.EffectiveScale;
                scale = ResolveInputCallerScale(run.GetDescription(_graph, stageIndex).InputDemand, 0, scale);
            }

            return scale;
        }

        private EffectiveScale BoundCallerScale(float density) =>
            EffectiveScale.At(
                MathF.Min(density, RenderScaleUtilities.SanitizeMaxWorkingScale(_options.MaxWorkingScale))
            );

        private void ReplayCore(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            if (fragment.Id is { } boundaryId && _cacheResolution.HasSelectedProducer(boundaryId))
            {
                IReadOnlyList<MaterializedRenderValue> boundaryValues = Materialize(
                    fragment,
                    destination,
                    fragment.EffectiveScale.IsUnbounded ? callerScale : null
                );
                if (fragment.ContributesValuesToTarget)
                    DrawValues(boundaryValues, destination);
                return;
            }

            bool canReplayMaterializedValue = fragment.Kind != RenderFragmentKind.BuiltInBackdropCapture;
            if (
                canReplayMaterializedValue
                && _values.TryGetValue(fragment, out IReadOnlyList<MaterializedRenderValue>? cachedValues)
            )
            {
                if (fragment.ContributesValuesToTarget)
                    DrawValues(cachedValues, destination);
                return;
            }

            if (
                fragment.CanBeUsedAsValueInput
                && canReplayMaterializedValue
                && _resourceUses.GetRemainingUseCount(fragment) > 1
            )
            {
                DrawMaterializedFragment(fragment, destination, callerScale);
                return;
            }

            if (
                _executionPlan.TryGetMembership(_graph, fragment, out ExecutionIslandMembership membership)
                && membership.Island.ShaderRun is not null
            )
            {
                if (TryExecuteCompiledShaderRunDirect(fragment, membership.Island.ShaderRun, destination, callerScale))
                {
                    return;
                }
                DrawMaterializedFragment(fragment, destination, callerScale);
                return;
            }

            switch (fragment.Kind)
            {
                case RenderFragmentKind.ContributeValues:
                    // The values belong to the input, and this is the one replay branch that materializes
                    // without delegating to a method whose own finally completes the use. Leaving it open
                    // holds the input's pooled target for the rest of the request, so a chain of these keeps
                    // one live intermediate per link instead of handing each back as it is drawn.
                    try
                    {
                        DrawValues(
                            MaterializeSingleInput(
                                fragment,
                                destination,
                                fragment.EffectiveScale.IsUnbounded ? callerScale : null
                            ),
                            destination
                        );
                    }
                    finally
                    {
                        CompleteFragmentUse(fragment.Inputs[0]);
                    }

                    return;
                case RenderFragmentKind.Opacity:
                case RenderFragmentKind.Blend:
                case RenderFragmentKind.OpacityMask:
                    ReplayIsland(fragment, destination, callerScale);
                    return;
                case RenderFragmentKind.Layer:
                    if (fragment.ContributesValuesToTarget)
                        DrawValues(Materialize(fragment, destination), destination);
                    else
                        _ = Materialize(fragment, destination);
                    return;
                case RenderFragmentKind.TargetLayerScope:
                    ReplayIsland(fragment, destination, callerScale);
                    return;
                case RenderFragmentKind.OpaqueSource:
                case RenderFragmentKind.OpaqueCombine:
                    if (TryReplayEngineSourceDirect(fragment, destination, callerScale))
                        return;
                    DrawMaterializedFragment(fragment, destination, callerScale);
                    return;
                case RenderFragmentKind.OpaqueMap:
                case RenderFragmentKind.OpaqueExpand:
                case RenderFragmentKind.MaterializedInput:
                case RenderFragmentKind.Shader:
                case RenderFragmentKind.ShaderGraph:
                case RenderFragmentKind.Geometry:
                    DrawMaterializedFragment(fragment, destination, callerScale);
                    return;
                case RenderFragmentKind.FilterEffectSegment:
                    if (TryReplayBuiltInSkiaFilterChainDirect(fragment, destination, callerScale))
                        return;
                    DrawMaterializedFragment(fragment, destination, callerScale);
                    return;
                case RenderFragmentKind.TargetCapture:
                    _ = Materialize(fragment, destination);
                    return;
                case RenderFragmentKind.BuiltInBackdropCapture:
                {
                    IReadOnlyList<MaterializedRenderValue> values = Materialize(fragment, destination);
                    if (values.Count != 1)
                    {
                        throw new InvalidOperationException(
                            "A built-in backdrop capture must produce one value for its publication sink."
                        );
                    }

                    IBuiltInBackdropCaptureSink sink = (
                        (BuiltInBackdropCaptureRenderFragmentPayload)fragment.Payload!
                    ).Identity;
                    AddValueReferences(values);
                    (_backdropCaptures ??= []).Add((sink, values[0]));
                    return;
                }
                case RenderFragmentKind.TargetCommand:
                case RenderFragmentKind.RawTargetCommand:
                case RenderFragmentKind.TargetScope:
                case RenderFragmentKind.RawTargetScope:
                    ReplayIsland(fragment, destination, callerScale);
                    return;
                default:
                    throw new InvalidOperationException("The recorded render-fragment kind is invalid.");
            }
        }

        // The kinds that run as an execution island of their own. Kept out of ReplayCore, whose other branches
        // would otherwise pay for a closure over its parameters on every replay.
        private void ReplayIsland(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            ExecutionIsland island = _executionLedger.Begin(fragment);
            switch (fragment.Kind)
            {
                case RenderFragmentKind.Opacity:
                    ReplayOpacity(fragment, destination, callerScale);
                    break;
                case RenderFragmentKind.Blend:
                    ReplayBlend(fragment, destination, callerScale);
                    break;
                case RenderFragmentKind.OpacityMask:
                    ReplayOpacityMask(fragment, destination, callerScale);
                    break;
                case RenderFragmentKind.TargetLayerScope:
                    ReplayTargetLayerScope(fragment, destination, callerScale);
                    break;
                case RenderFragmentKind.TargetCommand:
                    ExecuteTargetCommand(fragment, destination);
                    break;
                case RenderFragmentKind.RawTargetCommand:
                    ExecuteRawTargetCommand(fragment, destination);
                    break;
                case RenderFragmentKind.TargetScope:
                    ExecuteTargetScope(fragment, destination, callerScale);
                    break;
                case RenderFragmentKind.RawTargetScope:
                    ExecuteRawTargetScope(fragment, destination, callerScale);
                    break;
                default:
                    throw new InvalidOperationException("The recorded render-fragment kind is invalid.");
            }

            _executionLedger.Complete(island);
        }

        private void ReplayOpacity(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            float opacity = ((OpacityRenderFragmentPayload)fragment.Payload!).Opacity;
            RenderFragmentReference child = fragment.Inputs.Single();
            Action<MaterializedRenderValue, ImmediateCanvas>? savedCollector = _activeLayerDepthCollector;
            Action? savedClear = _activeLayerDepthClear;
            float savedOpacity = _activeLayerOpacity;
            bool useDirectOpacity =
                destination.CanUseDirectOpacity && !fragment.HasTargetEffects && CanReplayWithDirectOpacity(child);
            bool createsIsolatedLayer = !useDirectOpacity && !(destination.Opacity == 1f && opacity == 1f);
            if (ReferenceEquals(destination.Canvas, _activeLayerDepthCanvas))
            {
                _activeLayerOpacity = savedOpacity * Math.Clamp(opacity, 0f, 1f);
                if (_activeLayerOpacity <= 1e-4f)
                {
                    _activeLayerDepthCollector = null;
                    _activeLayerDepthClear = null;
                }
                else if (createsIsolatedLayer)
                {
                    // Inside an isolated SaveLayer, a nested BlendMode.Src only clears the inner SaveLayer, not the outer layer.
                    _activeLayerDepthClear = null;
                }
            }
            try
            {
                using (
                    useDirectOpacity
                        ? destination.PushDirectOpacity(opacity)
                        : destination.PushOpacity(opacity, ResolveSaveLayerBounds(fragment))
                )
                {
                    Replay(child, destination, callerScale);
                }
            }
            finally
            {
                _activeLayerDepthCollector = savedCollector;
                _activeLayerDepthClear = savedClear;
                _activeLayerOpacity = savedOpacity;
            }
        }

        private SKCanvas? _activeLayerDepthCanvas;
        private Action<MaterializedRenderValue, ImmediateCanvas>? _activeLayerDepthCollector;
        private Action? _activeLayerDepthClear;
        private float _activeLayerOpacity = 1f;
        private bool _activeLayerAllowsDepthlessCoverage = true;
        private bool _activeLayerDstOver;

        private void ReplayBlend(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            BlendMode blendMode = ((BlendRenderFragmentPayload)fragment.Payload!).BlendMode;
            RenderFragmentReference child = fragment.Inputs.Single();
            Action<MaterializedRenderValue, ImmediateCanvas>? savedCollector = _activeLayerDepthCollector;
            Action? savedClear = _activeLayerDepthClear;
            bool savedAllowsDepthless = _activeLayerAllowsDepthlessCoverage;
            bool savedDstOver = _activeLayerDstOver;
            // DstOut leaves the destination unchanged for a transparent source,
            // so a replay-safe source can erase directly without a coverage-changing
            // intermediate layer. Any other non-destructive mode can also draw directly
            // when the child emits a single non-overlapping draw.
            bool useDirect =
                (blendMode == BlendMode.DstOut && CanReplayWithDirectDstOut(child))
                || (
                    blendMode != BlendMode.DstOut
                    && !BlendModeRenderNode.RequiresFullTargetRegion(blendMode)
                    && destination.CanUseDirectBlendMode
                    && !child.HasTargetEffects
                    && CanReplayWithDirectOpacity(child)
                );
            if (ReferenceEquals(destination.Canvas, _activeLayerDepthCanvas))
            {
                if (blendMode == BlendMode.Src)
                {
                    _activeLayerDepthClear?.Invoke();
                }
                else if (blendMode == BlendMode.Dst)
                {
                    _activeLayerDepthCollector = null;
                    _activeLayerDepthClear = null;
                }
                else if (blendMode == BlendMode.DstOver)
                {
                    _activeLayerDstOver = true;
                    _activeLayerAllowsDepthlessCoverage = false;
                }
                else if (blendMode != BlendMode.SrcOver)
                {
                    _activeLayerAllowsDepthlessCoverage = false;
                }

                if (!useDirect && blendMode != BlendMode.Src)
                {
                    _activeLayerDepthClear = null;
                }
            }

            try
            {
                using (
                    useDirect
                        ? destination.PushDirectBlendMode(blendMode)
                        : destination.PushBlendMode(
                            blendMode,
                            BlendModeRenderNode.RequiresFullTargetRegion(blendMode)
                                ? null
                                : ResolveSaveLayerBounds(fragment)
                        )
                )
                {
                    Replay(child, destination, callerScale);
                }
            }
            finally
            {
                _activeLayerDepthCollector = savedCollector;
                _activeLayerDepthClear = savedClear;
                _activeLayerAllowsDepthlessCoverage = savedAllowsDepthless;
                _activeLayerDstOver = savedDstOver;
            }
        }

        /// <summary>
        /// Reports whether replaying <paramref name="fragment"/> emits at most one non-overlapping draw
        /// whose paint honors direct opacity and blend state, allowing isolation SaveLayer elision.
        /// </summary>
        private bool CanReplayWithDirectOpacity(RenderFragmentReference fragment)
        {
            if (fragment.HasTargetEffects)
                return false;

            if (fragment.Id is { } boundaryId && _cacheResolution.HasSelectedProducer(boundaryId))
            {
                return fragment.ValueCardinality.Equals(RenderValueCardinality.Single);
            }

            if (
                fragment.Kind != RenderFragmentKind.BuiltInBackdropCapture
                && _values.TryGetValue(fragment, out IReadOnlyList<MaterializedRenderValue>? cachedValues)
            )
            {
                return cachedValues.Count <= 1;
            }

            if (
                fragment.CanBeUsedAsValueInput
                && fragment.Kind != RenderFragmentKind.BuiltInBackdropCapture
                && _resourceUses.GetRemainingUseCount(fragment) > 1
            )
            {
                return fragment.ValueCardinality.Equals(RenderValueCardinality.Single);
            }

            if (
                _executionPlan.TryGetMembership(_graph, fragment, out ExecutionIslandMembership membership)
                && membership.Island.ShaderRun is not null
            )
            {
                return fragment.ValueCardinality.Equals(RenderValueCardinality.Single);
            }

            return fragment.Kind switch
            {
                RenderFragmentKind.OpaqueSource => ((OpaqueRenderFragmentPayload)fragment.Payload!)
                    .Description
                    .SupportsDirectOpacity,
                RenderFragmentKind.OpaqueMap
                or RenderFragmentKind.OpaqueExpand
                or RenderFragmentKind.MaterializedInput
                or RenderFragmentKind.Shader
                or RenderFragmentKind.ShaderGraph
                or RenderFragmentKind.Geometry
                or RenderFragmentKind.Layer
                or RenderFragmentKind.ContributeValues => fragment.ValueCardinality.Equals(
                    RenderValueCardinality.Single
                ),
                RenderFragmentKind.Opacity or RenderFragmentKind.TargetScope => fragment.Inputs.Length == 1
                    && CanReplayWithDirectOpacity(fragment.Inputs[0]),
                _ => false,
            };
        }

        /// <summary>
        /// Bounds for a bounded isolation SaveLayer (Opacity or non-destructive Blend), or null when the
        /// fragment can affect the target outside its value bounds.
        /// </summary>
        private Rect? ResolveSaveLayerBounds(RenderFragmentReference fragment)
        {
            if (fragment.HasTargetEffects)
                return null;

            Rect required = ResolveFragmentRequirement(fragment, fragment.Bounds);
            if (RenderRectValidation.IsFiniteNonNegative(required) && required.Width > 0 && required.Height > 0)
                return required;

            return
                RenderRectValidation.IsFiniteNonNegative(fragment.Bounds)
                && fragment.Bounds.Width > 0
                && fragment.Bounds.Height > 0
                ? fragment.Bounds
                : null;
        }

        /// <summary>Opens a canvas over one materialized value's buffer, sized and placed from the value.</summary>
        private ImmediateCanvas CreateValueCanvas(MaterializedRenderValue value) =>
            CreateExecutorCanvas(
                value.Target,
                value.EffectiveScale.Value,
                _options.MaxWorkingScale,
                value.RasterBounds.Size,
                _options.Intent,
                value.DeviceBounds.Position
            );

        private sealed class PendingBackdropPublication(
            IBuiltInBackdropCaptureSink sink,
            Bitmap? bitmap,
            RenderTarget? gpuTarget,
            float density
        )
        {
            public IBuiltInBackdropCaptureSink Sink { get; } = sink;

            public Bitmap? Bitmap { get; set; } = bitmap;

            public RenderTarget? GpuTarget { get; set; } = gpuTarget;

            public float Density { get; } = density;
        }
    }

    private sealed class MaterializedRenderValue : IDisposable
    {
        private readonly RenderTargetLease? _lease;
        private readonly EffectTargetRenderTargetLease? _effectTargetLease;

        public MaterializedRenderValue(
            RenderTarget target,
            Rect bounds,
            EffectiveScale effectiveScale,
            PixelRect deviceBounds,
            Vector deviceGridOffset = default,
            Rect? completeBounds = null,
            bool preserveImperativeRasterPlacement = false
        )
            : this(
                target ?? throw new ArgumentNullException(nameof(target)),
                lease: null,
                effectTargetLease: null,
                bounds,
                effectiveScale,
                deviceBounds,
                deviceGridOffset,
                completeBounds,
                preserveImperativeRasterPlacement
            ) { }

        public MaterializedRenderValue(
            RenderTargetLease lease,
            Rect bounds,
            EffectiveScale effectiveScale,
            PixelRect deviceBounds,
            Vector deviceGridOffset = default,
            Rect? completeBounds = null
        )
            : this(
                (lease ?? throw new ArgumentNullException(nameof(lease))).Target,
                lease,
                effectTargetLease: null,
                bounds,
                effectiveScale,
                deviceBounds,
                deviceGridOffset,
                completeBounds,
                preserveImperativeRasterPlacement: false
            ) { }

        public MaterializedRenderValue(
            EffectTargetRenderTargetLease lease,
            Rect bounds,
            EffectiveScale effectiveScale,
            PixelRect deviceBounds,
            Vector deviceGridOffset = default,
            Rect? completeBounds = null,
            bool preserveImperativeRasterPlacement = false
        )
            : this(
                (lease ?? throw new ArgumentNullException(nameof(lease))).Target,
                lease: null,
                effectTargetLease: lease,
                bounds,
                effectiveScale,
                deviceBounds,
                deviceGridOffset,
                completeBounds,
                preserveImperativeRasterPlacement
            ) { }

        private MaterializedRenderValue(
            RenderTarget target,
            RenderTargetLease? lease,
            EffectTargetRenderTargetLease? effectTargetLease,
            Rect bounds,
            EffectiveScale effectiveScale,
            PixelRect deviceBounds,
            Vector deviceGridOffset,
            Rect? completeBounds,
            bool preserveImperativeRasterPlacement
        )
        {
            ValidatePhysicalFootprint(
                target,
                bounds,
                effectiveScale,
                deviceBounds,
                deviceGridOffset,
                preserveImperativeRasterPlacement
            );
            _lease = lease;
            _effectTargetLease = effectTargetLease;
            Target = target;
            Bounds = bounds;
            CompleteBounds = completeBounds ?? bounds;
            EffectiveScale = effectiveScale;
            DeviceBounds = deviceBounds;
            DeviceGridOffset = deviceGridOffset;
            PreserveImperativeRasterPlacement = preserveImperativeRasterPlacement;
        }

        public RenderTarget Target { get; }

        public Rect Bounds { get; set; }

        public Rect CompleteBounds { get; }

        public TextPartTag? TextPart { get; set; }

        public RenderDepthSnapshot? Depth { get; private set; }

        /// <summary>Takes ownership of <paramref name="depth"/> (disposing any prior depth on this value).</summary>
        public void SetDepth(RenderDepthSnapshot? depth)
        {
            if (ReferenceEquals(Depth, depth))
                return;

            Depth?.Dispose();
            Depth = depth;
        }

        /// <summary>Attaches a ref-counted handle sharing <paramref name="depth"/>.</summary>
        public void AttachDepthCopy(RenderDepthSnapshot? depth)
        {
            SetDepth(depth?.AddRef());
        }

        /// <summary>Detaches and returns the depth snapshot, transferring ownership to the caller.</summary>
        public RenderDepthSnapshot? DetachDepth()
        {
            RenderDepthSnapshot? depth = Depth;
            Depth = null;
            return depth;
        }

        public EffectiveScale EffectiveScale { get; }

        public PixelRect DeviceBounds { get; }

        public Vector DeviceGridOffset { get; }

        public Rect RasterBounds => DeviceBounds.ToRect(EffectiveScale.Value).Translate(-DeviceGridOffset);

        /// <summary>
        /// Gets the transform from this value's own coordinates to the buffer its device bounds were
        /// allocated against, carrying the device-grid phase the allocation was aligned to.
        /// </summary>
        public Matrix RasterAlignmentTransform
        {
            get
            {
                Vector translation = DeviceGridAlignment.ResolveRasterTranslation(
                    DeviceBounds,
                    DeviceGridOffset,
                    EffectiveScale.Value
                );
                return Matrix.CreateTranslation(translation.X, translation.Y);
            }
        }

        public bool PreserveImperativeRasterPlacement { get; }

        public RenderTarget TransferToAcceptedCache()
        {
            if (_effectTargetLease is not null)
                return _effectTargetLease.TransferToAcceptedCache();
            if (_lease is null)
            {
                throw new InvalidOperationException(
                    "Only a renderer-owned pooled capture can transfer into a persistent node cache."
                );
            }

            return _lease.TransferToAcceptedCache();
        }

        public void Dispose()
        {
            Depth?.Dispose();
            Depth = null;
            if (_effectTargetLease is not null)
                _effectTargetLease.Dispose();
            else if (_lease is not null)
                _lease.Dispose();
            else
                Target.Dispose();
        }

        private static void ValidatePhysicalFootprint(
            RenderTarget target,
            Rect bounds,
            EffectiveScale effectiveScale,
            PixelRect deviceBounds,
            Vector deviceGridOffset,
            bool preserveImperativeRasterPlacement = false
        )
        {
            if (effectiveScale.IsUnbounded)
                throw new ArgumentException(
                    "A materialized value requires a concrete density.",
                    nameof(effectiveScale)
                );
            if (deviceBounds.Size != new PixelSize(target.Width, target.Height))
            {
                throw new ArgumentException(
                    "A materialized value's device bounds must match its backing target size.",
                    nameof(deviceBounds)
                );
            }

            if (preserveImperativeRasterPlacement)
                return;

            PixelRect semanticDeviceBounds = PixelRect.FromRect(
                bounds.Translate(deviceGridOffset),
                effectiveScale.Value
            );
            if (!DeviceBoundsValidation.Covers(deviceBounds, semanticDeviceBounds))
            {
                throw new ArgumentException(
                    "A materialized value's device bounds must contain its semantic bounds.",
                    nameof(deviceBounds)
                );
            }
        }
    }
}
