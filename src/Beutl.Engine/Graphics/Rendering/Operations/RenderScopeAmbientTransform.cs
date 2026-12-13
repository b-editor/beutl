namespace Beutl.Graphics.Rendering;

/// <summary>
/// Declares the matrix a guarded scope replays its input under, and how that matrix composes with the ambient
/// transform its ancestors contribute.
/// </summary>
/// <remarks>
/// <see cref="TransformOperator.Prepend"/> is complete as declared. Append and Set depend on the ambient, so
/// <see cref="Requests.AmbientScopeTransformResolver"/> rewrites them into the input-space matrix after recording.
/// What they should mean under a <see cref="RenderScopeTransformSpace.AmbientTarget"/> scope is open:
/// https://github.com/b-editor/beutl/issues/2423.
/// </remarks>
internal readonly record struct RenderScopeAmbientTransform(
    Matrix Matrix,
    TransformOperator Composition,
    Rect? TargetDomain)
{
    /// <summary>Gets whether this declaration needs the ambient transform before it can be replayed.</summary>
    public bool DependsOnAmbient => Composition != TransformOperator.Prepend;

    /// <summary>
    /// Resolves the input-space matrix this scope replays under when its ancestors contribute
    /// <paramref name="ambient"/>.
    /// </summary>
    /// <remarks>
    /// A singular ambient has no inverse, so the declaration stands as written
    /// (https://github.com/b-editor/beutl/issues/2422).
    /// </remarks>
    public Matrix Resolve(Matrix ambient)
    {
        if (!DependsOnAmbient || !ambient.TryInvert(out Matrix inverse))
            return Matrix;

        // Row-vector composition: `a * b` applies a and then b, so `ambient * Matrix * inverse` composed with
        // the ambient is `ambient * Matrix` - the ambient followed by an appended matrix - and
        // `Matrix * inverse` composed with it is `Matrix` alone, which is what Set means.
        return Composition == TransformOperator.Append
            ? ambient * Matrix * inverse
            : Matrix * inverse;
    }

    /// <summary>The ambient a scope replaying under <paramref name="effective"/> hands to its input.</summary>
    public static Matrix Compose(Matrix effective, Matrix ambient) => effective * ambient;

    /// <summary>
    /// Builds the scope a declared transform replays as, over the matrix <see cref="Resolve"/> produced.
    /// </summary>
    /// <param name="declaration">
    /// The declaration the scope keeps, so a later resolution pass reads what was declared rather than what a
    /// previous pass derived.
    /// </param>
    /// <param name="effective">The input-space matrix the scope replays under.</param>
    /// <param name="capturesBackingTarget">
    /// Whether a built-in backdrop inside this scope reads the backing target from outside its materialization.
    /// </param>
    public static TargetScopeDescription CreateScope(
        RenderScopeAmbientTransform declaration,
        Matrix effective,
        bool capturesBackingTarget)
    {
        var maps = new AffineScopeMaps(effective, declaration.TargetDomain);
        RenderBoundsContract bounds = effective.HasInverse
            ? RenderBoundsContract.Create(maps, s_boundsIdentity)
            : RenderBoundsContract.CreateFullInput(maps, s_transformBounds);

        return TargetScopeDescription.CreateValueReplayMap(
            effective,
            ExecuteTransform,
            bounds,
            RenderHitTestContract.Custom(maps, s_hitTestIdentity),
            RenderScaleContract.MapInputSupply(maps, s_scaleIdentity),
            RenderDeviceGridSensitivity.Insensitive,
            effective.IsIdentity
                ? RenderDeviceGridMapping.Preserved
                : RenderDeviceGridMapping.Remapped,
            capturesBackingTarget,
            ambientTransform: declaration,
            resolvedTransform: effective);
    }

    private static void ExecuteTransform(TargetScopeSession session, Matrix transform)
    {
        session.Canvas.Use(
            (Session: session, Transform: transform),
            static (canvas, state) =>
            {
                using (canvas.PushTransform(state.Transform))
                {
                    state.Session.ReplayInput();
                }
            });
    }

    // The identities the TState contract factories would give these maps. The maps are the same code on every
    // recording, so the identities are made once instead of being boxed again for every transform on every frame.
    private static readonly Func<AffineScopeMaps, Rect, Rect> s_transformBounds =
        static (maps, value) => maps.TransformBounds(value);

    private static readonly object s_boundsIdentity = RenderBoundsStructuralIdentity.Create(
        s_transformBounds,
        static (AffineScopeMaps maps, Rect value) => maps.GetRequiredInputBounds(value));

    private static readonly object s_hitTestIdentity = RenderDescriptionValidation.StructuralIdentityOf(
        static (AffineScopeMaps maps, RenderHitTestContext context, Point point) => maps.HitTest(context, point));

    private static readonly object s_scaleIdentity = RenderScaleContract.CreateMapInputSupplyIdentity(
        static (AffineScopeMaps maps, EffectiveScale supply) => maps.MapSupply(supply),
        static (AffineScopeMaps maps, EffectiveScale demand) => maps.MapDemand(demand));

    /// <summary>
    /// Answers all three metadata contracts of one scope, where the contract factories would make a binding and
    /// a delegate for each map.
    /// </summary>
    private sealed class AffineScopeMaps(Matrix transform, Rect? deliveredTo)
        : IRenderBoundsMap, IRenderScaleMap, IRenderHitTestMap
    {
        private readonly Matrix _inverse = transform.HasInverse ? transform.Invert() : default;

        public Rect TransformBounds(Rect value) => value.TransformToDeliveredAABB(transform, deliveredTo);

        public Rect GetRequiredInputBounds(Rect value) => value.TransformToAABB(_inverse);

        public bool HitTest(RenderHitTestContext context, Point point)
            => transform.HasInverse && context.Inputs[0].HitTest(point * _inverse);

        public EffectiveScale MapSupply(EffectiveScale supply) => TransformRenderNode.RescaleDensity(supply, transform);

        public EffectiveScale MapDemand(EffectiveScale demand) => TransformRenderNode.RescaleDemand(demand, transform);
    }
}
