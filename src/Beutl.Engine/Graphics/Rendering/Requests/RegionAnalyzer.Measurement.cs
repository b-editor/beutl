namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    private static RenderNodeMeasurement Measure(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        Rect[] queryBoundsByIndex
    )
    {
        Rect outputBounds = default;
        Rect queryBounds = default;
        int minimum = 0;
        int? maximum = 0;
        float densestSupply = 0;
        bool hasContributingValues = false;
        bool hasTargetEffects = false;

        for (int i = 0; i < roots.Count; i++)
        {
            RenderFragmentReference root = roots[i];
            minimum = checked(minimum + root.ValueCardinality.Minimum);
            maximum =
                maximum is null || root.ValueCardinality.Maximum is null
                    ? null
                    : checked(maximum.Value + root.ValueCardinality.Maximum.Value);
            hasContributingValues |= root.ContributesValuesToTarget;
            hasTargetEffects |= root.HasTargetEffects;

            if (root.ContributesValuesToTarget)
                outputBounds = outputBounds.Union(root.Bounds);
            if (TargetWriteMetadataResolver.Resolve(root, options.TargetDomain) is { } affected)
                outputBounds = outputBounds.Union(affected);
            queryBounds = queryBounds.Union(queryBoundsByIndex[GetIndex(root)]);

            if (!root.EffectiveScale.IsUnbounded)
                densestSupply = MathF.Max(densestSupply, root.EffectiveScale.Value);
        }

        if (options.TargetDomain is { } targetDomain)
            outputBounds = outputBounds.Intersect(targetDomain);

        EffectiveScale effectiveScale = densestSupply > 0 ? EffectiveScale.At(densestSupply) : EffectiveScale.Unbounded;
        return new RenderNodeMeasurement(
            outputBounds,
            queryBounds,
            effectiveScale,
            RenderValueCardinality.Range(minimum, maximum),
            roots.Count > 0,
            hasContributingValues,
            hasTargetEffects
        );
    }

    private static Rect ComputeQueryBounds(
        RenderFragmentReference reference,
        int maxFragmentIndex,
        Rect[] queryBoundsByIndex,
        ref Rect[]? declaredFootprintsByIndex,
        ref bool[]? declaredFootprintComputed
    )
    {
        if (reference.Kind is RenderFragmentKind.TargetCapture or RenderFragmentKind.BuiltInBackdropCapture)
        {
            return reference.ContributesValuesToTarget ? reference.Bounds : Rect.Empty;
        }

        if (reference.Payload is TargetCommandRenderFragmentPayload command)
            return command.Description.QueryBounds;
        if (reference.Payload is RawTargetCommandRenderFragmentPayload rawCommand)
            return rawCommand.Description.QueryBounds;
        if (reference.Payload is LayerRenderFragmentPayload layerPayload)
        {
            if (layerPayload is { DomainIsQueryFootprint: true, Domain: { } queryFootprint })
                return queryFootprint;

            Rect layerQuery = Rect.Empty;
            for (int i = 0; i < reference.Inputs.Length; i++)
                layerQuery = layerQuery.Union(queryBoundsByIndex[GetIndex(reference.Inputs[i])]);
            return layerQuery.Intersect(layerPayload.Domain ?? reference.Bounds);
        }
        if (reference.ContributesValuesToTarget)
        {
            declaredFootprintsByIndex ??= new Rect[maxFragmentIndex];
            declaredFootprintComputed ??= new bool[maxFragmentIndex];
            Rect declaredQueryFootprint = ResolveDeclaredQueryFootprint(
                reference,
                declaredFootprintsByIndex,
                declaredFootprintComputed
            );
            return reference.Bounds.Union(declaredQueryFootprint);
        }
        if (reference.Kind == RenderFragmentKind.OpacityMask)
        {
            return reference.Inputs.IsDefaultOrEmpty ? Rect.Empty : queryBoundsByIndex[GetIndex(reference.Inputs[0])];
        }

        Rect result = default;
        for (int i = 0; i < reference.Inputs.Length; i++)
            result = result.Union(queryBoundsByIndex[GetIndex(reference.Inputs[i])]);

        return MapQueryBoundsThroughScope(reference, result);
    }

    // A fixed-size viewport declares a query footprint wider than what it draws, and every value-contributing
    // ancestor above it reports only its own content-derived bounds. Computed lazily and memoized by fragment
    // index so non-value scopes wrapping clipping layers never transform an unclipped union.
    private static Rect ResolveDeclaredQueryFootprint(
        RenderFragmentReference root,
        Rect[] declaredFootprintsByIndex,
        bool[] computedByIndex
    )
    {
        int rootIdx = GetIndex(root);
        if (computedByIndex[rootIdx])
            return declaredFootprintsByIndex[rootIdx];

        if (root.Payload is LayerRenderFragmentPayload { DomainIsQueryFootprint: true, Domain: { } rootQueryFootprint })
        {
            declaredFootprintsByIndex[rootIdx] = rootQueryFootprint;
            computedByIndex[rootIdx] = true;
            return rootQueryFootprint;
        }

        if (root.Inputs.IsDefaultOrEmpty)
        {
            declaredFootprintsByIndex[rootIdx] = Rect.Empty;
            computedByIndex[rootIdx] = true;
            return Rect.Empty;
        }

        // Fast path: all direct inputs already computed (no Stack allocation needed).
        bool allInputsComputed = true;
        for (int i = 0; i < root.Inputs.Length; i++)
        {
            if (!computedByIndex[GetIndex(root.Inputs[i])])
            {
                allInputsComputed = false;
                break;
            }
        }

        if (allInputsComputed)
        {
            Rect directResult = default;
            for (int i = 0; i < root.Inputs.Length; i++)
                directResult = directResult.Union(declaredFootprintsByIndex[GetIndex(root.Inputs[i])]);

            Rect mapped = MapQueryBoundsThroughScope(root, directResult);
            declaredFootprintsByIndex[rootIdx] = mapped;
            computedByIndex[rootIdx] = true;
            return mapped;
        }

        var stack = new Stack<(RenderFragmentReference Fragment, bool Expanded)>();
        stack.Push((root, false));
        while (stack.TryPop(out var item))
        {
            RenderFragmentReference current = item.Fragment;
            int idx = GetIndex(current);
            if (computedByIndex[idx])
                continue;

            if (
                current.Payload is LayerRenderFragmentPayload
                {
                    DomainIsQueryFootprint: true,
                    Domain: { } queryFootprint
                }
            )
            {
                declaredFootprintsByIndex[idx] = queryFootprint;
                computedByIndex[idx] = true;
                continue;
            }

            if (!item.Expanded && !current.Inputs.IsDefaultOrEmpty)
            {
                stack.Push((current, true));
                for (int i = current.Inputs.Length - 1; i >= 0; i--)
                {
                    RenderFragmentReference input = current.Inputs[i];
                    if (!computedByIndex[GetIndex(input)])
                        stack.Push((input, false));
                }
                continue;
            }

            Rect result = default;
            for (int i = 0; i < current.Inputs.Length; i++)
                result = result.Union(declaredFootprintsByIndex[GetIndex(current.Inputs[i])]);

            declaredFootprintsByIndex[idx] = MapQueryBoundsThroughScope(current, result);
            computedByIndex[idx] = true;
        }

        return declaredFootprintsByIndex[rootIdx];
    }

    private static Rect MapQueryBoundsThroughScope(RenderFragmentReference reference, Rect result)
    {
        if (result.Width == 0 || result.Height == 0)
            return Rect.Empty;

        return reference.Payload switch
        {
            TargetScopeRenderFragmentPayload scope => scope.Description.Bounds.TransformBounds(result),
            RawTargetScopeRenderFragmentPayload scope => scope.Description.Bounds.TransformBounds(result),
            TargetLayerScopeRenderFragmentPayload layer => layer.Region.Kind == TargetRegionKind.Region
                ? result.Intersect(layer.Region.Value)
            : layer.Region.Kind == TargetRegionKind.Empty ? Rect.Empty
            : result,
            _ => result,
        };
    }
}
