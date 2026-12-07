using System.Collections.Immutable;

using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    /// <param name="destinationScale">The density the roots' values are drawn into.</param>
    private static RequiredRegion GetRootRequirement(
        RenderFragmentReference root,
        Rect finalCommitBounds,
        Rect? targetDomain,
        float destinationScale)
    {
        RequiredRegion result = RequiredRegion.Empty;
        if (root.ContributesValuesToTarget)
        {
            result = result.Union(RequiredRegion.Region(
                AddEnlargementMargin(finalCommitBounds, root.EffectiveScale, destinationScale).Intersect(root.Bounds)));
        }

        if (TargetWriteMetadataResolver.Resolve(root, targetDomain) is { } affected)
        {
            result = result.Union(
                RequiredRegion.Region(finalCommitBounds.Intersect(affected)));
        }

        return result;
    }

    // A value of a lower density is enlarged into the destination with filtering, so the outermost pixels read the
    // texels just past what they cover, as under a transform (#4096). The margin is whole pixels of the destination, so
    // the region keeps its place on the destination's grid: an effect lays its targets out from their logical origin. A
    // denser value is reduced, and each pixel's centre then lies past the centre of the value's first texel.
    private static Rect AddEnlargementMargin(Rect committed, EffectiveScale density, float destinationScale)
    {
        if (density.IsUnbounded
            || density.Value >= destinationScale
            || committed.Width <= 0
            || committed.Height <= 0)
        {
            return committed;
        }

        return committed.Inflate(MathF.Ceiling(2 * destinationScale / density.Value) / destinationScale);
    }

    private static bool TryGetSingleInputRequirement(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain,
        out RequiredRegion inputRequirement)
    {
        switch (reference.Payload)
        {
            case ShaderRenderFragmentPayload shader:
                inputRequirement = MapUnarySingle(reference, outputRequirement, shader.Description.Bounds);
                return true;
            case GeometryRenderFragmentPayload geometry:
                inputRequirement = MapUnarySingle(reference, outputRequirement, geometry.Description.Bounds);
                return true;
            case TargetScopeRenderFragmentPayload scope:
                inputRequirement = MapTargetScopeSingle(
                    reference,
                    outputRequirement,
                    scope.Description.Bounds,
                    targetDomain,
                    scope.Description.IsValueReplayMap
                    || scope.Description.DeviceGridMapping == RenderDeviceGridMapping.Remapped);
                return true;
            case BlendRenderFragmentPayload blend
                when BlendModeRenderNode.RequiresFullTargetRegion(blend.BlendMode):
                inputRequirement = outputRequirement.Intersect(reference.Inputs[0].Bounds);
                return true;
            case OpacityRenderFragmentPayload:
            case BlendRenderFragmentPayload:
                inputRequirement = RestrictToSemanticCoverage(reference.Inputs[0], outputRequirement, targetDomain);
                return true;
            case RawTargetScopeRenderFragmentPayload:
            case TargetCommandRenderFragmentPayload:
            case RawTargetCommandRenderFragmentPayload:
                inputRequirement = RequiredRegion.Full;
                return true;
            case null:
                inputRequirement = outputRequirement.IsFull
                    ? RequiredRegion.Full
                    : outputRequirement.Intersect(reference.Inputs[0].Bounds);
                return true;
            default:
                inputRequirement = default;
                return false;
        }
    }

    private static RequiredRegion MapUnarySingle(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds)
    {
        if (bounds.RequiresFullInput)
            return RequiredRegion.Full;
        if (outputRequirement.IsFull
            && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.Identity,
            })
        {
            return RequiredRegion.Full;
        }

        Rect requested = outputRequirement.Resolve(reference.Bounds);
        Rect required = bounds.GetRequiredInputBounds(requested);
        return RequiredRegion.Region(required.Intersect(reference.Inputs[0].Bounds));
    }

    private static RequiredRegion MapTargetScopeSingle(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds,
        Rect? targetDomain,
        bool resamplesInput)
    {
        if (reference.CanBeUsedAsValueInput && outputRequirement.Intersect(reference.Bounds).IsEmpty)
            return RequiredRegion.Empty;

        RequiredRegion required;
        if (bounds.RequiresFullInput)
        {
            required = RequiredRegion.Full;
        }
        else if (outputRequirement.IsFull
                 && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
                 {
                     Kind: RenderBoundsContractKind.Identity,
                 })
        {
            required = RequiredRegion.Full;
        }
        else
        {
            Rect requested = outputRequirement.Resolve(ResolveSemanticBounds(reference, targetDomain));
            Rect input = bounds.GetRequiredInputBounds(requested);
            if (resamplesInput && reference.Inputs[0].EffectiveScale is { IsUnbounded: false } supply)
                input = input.Inflate(2 / supply.Value);
            required = RequiredRegion.Region(input);
        }

        Rect? inputTargetDomain = targetDomain is { } domain
            ? bounds.GetRequiredInputBounds(domain)
            : null;
        return RestrictToSemanticCoverage(reference.Inputs[0], required, inputTargetDomain);
    }

    private static ImmutableArray<RequiredRegion> GetInputRequirements(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain)
    {
        if (reference.Inputs.IsDefaultOrEmpty)
            return [];
        if (outputRequirement.IsEmpty)
            return RepeatInputs(RequiredRegion.Empty, reference.Inputs.Length);

        return reference.Payload switch
        {
            ShaderRenderFragmentPayload shader
                => MapUnary(reference, outputRequirement, shader.Description.Bounds),
            ShaderGraphRenderFragmentPayload graph => MapShaderGraph(reference, outputRequirement, graph),
            GeometryRenderFragmentPayload geometry
                => MapUnary(reference, outputRequirement, geometry.Description.Bounds),
            TargetScopeRenderFragmentPayload scope
                => MapTargetScope(
                    reference,
                    outputRequirement,
                    scope.Description.Bounds,
                    targetDomain,
                    // A transform scope draws its value under its matrix, and with an identity matrix still at the density
                    // of what it draws into. A public scope's matrix is hidden in its callback, but its declared grid mapping
                    // says whether it replays its input onto another grid.
                    scope.Description.IsValueReplayMap
                    || scope.Description.DeviceGridMapping == RenderDeviceGridMapping.Remapped),
            RawTargetScopeRenderFragmentPayload
                => FullInputs(reference),
            OpaqueRenderFragmentPayload opaque
                => MapOpaque(reference, outputRequirement, opaque.Description.Bounds),
            TargetCommandRenderFragmentPayload or RawTargetCommandRenderFragmentPayload
                => FullInputs(reference),
            FilterEffectSegmentRenderFragmentPayload effectItem
                => MapEffectItem(reference, outputRequirement, effectItem, targetDomain),
            BlendRenderFragmentPayload blend
                when BlendModeRenderNode.RequiresFullTargetRegion(blend.BlendMode)
                => MapDestructiveBlendInput(reference, outputRequirement),
            OpacityRenderFragmentPayload or BlendRenderFragmentPayload
                => MapScopedIdentityInputs(reference, outputRequirement, targetDomain),
            OpacityMaskRenderFragmentPayload
                => MapOpacityMask(reference, outputRequirement, targetDomain),
            LayerRenderFragmentPayload layer
                => MapScopeInputs(reference, outputRequirement, layer.Domain ?? reference.Bounds),
            TargetLayerScopeRenderFragmentPayload layer
                => MapScopeInputs(
                    reference,
                    outputRequirement,
                    ResolveTargetRegion(layer.Region, targetDomain)),
            _ => MapIdentityInputs(reference, outputRequirement),
        };
    }

    private static ImmutableArray<RequiredRegion> MapShaderGraph(RenderFragmentReference reference,
        RequiredRegion outputRequirement, ShaderGraphRenderFragmentPayload graph)
    {
        // A collection's union stands for each of its values only when the graph reads around the points it draws: what a
        // value reads then lies within what the union reads.
        if (outputRequirement.IsFull
            || (reference.Inputs[0].ValueCardinality.Maximum != 1 && !graph.Description.ReadsAroundEachPoint))
            return FullInputs(reference);
        Rect bounds = reference.Inputs[0].Bounds;
        if (bounds.Width == 0 || bounds.Height == 0) return FullInputs(reference);
        Rect required = outputRequirement.ResolveWithin(reference.Bounds);
        float scale = graph.ClampDensity(reference.Inputs[0], reference.EffectiveScale.Value, required);
        float inputScale = ShaderGraphRenderFragmentPayload.InputDensity(reference.Inputs[0], scale);
        var pixels = PixelRect.FromRect(bounds, inputScale);
        // A graph that keeps its source whole lays the part it reads into all of the source's bounds, at the density the
        // part comes at. When all of them would not fit at that density, it asks for the whole source, which then comes at
        // a density that fits, as it does for a graph that does not say what it reads.
        if (!graph.Description.AcceptsPartialSource && !BufferDimensionBudget.EngineCeiling.Fits(pixels.Size))
            return FullInputs(reference);
        var source = ShaderImageFrame.FromPixels(bounds, pixels, inputScale, default);
        var regions = new ShaderGraphRegions(graph.Description, source, scale, default, required);
        // A generated output still needs the incoming value's existence and complete logical bounds.
        return regions.SourceRegion.IsEmpty
            ? FullInputs(reference)
            : [RequiredRegion.Region(regions.SourceRegion), .. RepeatInputs(RequiredRegion.Full, reference.Inputs.Length - 1)];
    }

    private static ImmutableArray<RequiredRegion> MapUnary(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds)
    {
        if (reference.Inputs.Length != 1)
            throw new InvalidOperationException("A unary bounds contract requires exactly one input fragment.");
        if (bounds.RequiresFullInput)
            return [RequiredRegion.Full];
        if (outputRequirement.IsFull
            && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.Identity,
            })
        {
            return [RequiredRegion.Full];
        }

        Rect requested = outputRequirement.Resolve(reference.Bounds);
        Rect required = bounds.GetRequiredInputBounds(requested);
        return [RequiredRegion.Region(required.Intersect(reference.Inputs[0].Bounds))];
    }

    /// <param name="resamplesInput">Whether the scope replays its input onto another grid, as under a matrix.</param>
    private static ImmutableArray<RequiredRegion> MapTargetScope(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds,
        Rect? targetDomain,
        bool resamplesInput)
    {
        if (reference.Inputs.Length != 1)
            throw new InvalidOperationException("A target scope requires exactly one input fragment.");

        // MaterializeValueReplayMap skips the input when the selected output is empty. Resolve even a
        // Full requirement against that output before a singular transform requests its complete input.
        if (reference.CanBeUsedAsValueInput && outputRequirement.Intersect(reference.Bounds).IsEmpty)
            return [RequiredRegion.Empty];

        RequiredRegion required;
        if (bounds.RequiresFullInput)
        {
            required = RequiredRegion.Full;
        }
        else if (outputRequirement.IsFull
                 && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
                 {
                     Kind: RenderBoundsContractKind.Identity,
                 })
        {
            required = RequiredRegion.Full;
        }
        else
        {
            Rect requested = outputRequirement.Resolve(ResolveSemanticBounds(reference, targetDomain));
            Rect input = bounds.GetRequiredInputBounds(requested);
            // A value drawn under the matrix is filtered: the outermost pixels read the texels next to what the matrix
            // maps them to, and the value's raster can sit off the destination's grid by a phase. A vector input is
            // drawn again under the matrix and reads nothing past it.
            if (resamplesInput && reference.Inputs[0].EffectiveScale is { IsUnbounded: false } supply)
                input = input.Inflate(2 / supply.Value);
            required = RequiredRegion.Region(input);
        }

        Rect? inputTargetDomain = targetDomain is { } domain
            ? bounds.GetRequiredInputBounds(domain)
            : null;
        return [RestrictToSemanticCoverage(reference.Inputs[0], required, inputTargetDomain)];
    }

    private static ImmutableArray<RequiredRegion> MapOpaque(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        OpaqueRenderBoundsContract bounds)
    {
        if (RequiresFullInputs(bounds))
            return FullInputs(reference);
        if (outputRequirement.IsFull && IsIdentityMap(bounds))
            return FullInputs(reference);

        Rect requested = outputRequirement.Resolve(reference.Bounds);
        Rect[] inputBounds = reference.Inputs.SelectToArray(static input => input.Bounds);
        IReadOnlyList<Rect> required = bounds.GetRequiredInputBounds(requested, inputBounds);
        var result = ImmutableArray.CreateBuilder<RequiredRegion>(required.Count);
        for (int index = 0; index < required.Count; index++)
        {
            result.Add(RequiredRegion.Region(required[index].Intersect(inputBounds[index])));
        }

        return result.MoveToImmutable();
    }

    private static bool RequiresFullInputs(OpaqueRenderBoundsContract bounds)
    {
        if (bounds.Kind == OpaqueRenderBoundsKind.FullInputs)
            return true;

        return bounds.StructuralIdentity is OpaqueRenderBoundsStructuralIdentity
        {
            Kind: OpaqueRenderBoundsKind.Map,
            ForwardIdentity: RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.FullInput or RenderBoundsContractKind.CustomFullInput,
            },
        };
    }

    private static bool IsIdentityMap(OpaqueRenderBoundsContract bounds)
    {
        return bounds.StructuralIdentity is OpaqueRenderBoundsStructuralIdentity
        {
            Kind: OpaqueRenderBoundsKind.Map,
            ForwardIdentity: RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.Identity,
            },
        };
    }

    private static ImmutableArray<RequiredRegion> MapScopedIdentityInputs(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain)
    {
        var result = ImmutableArray.CreateBuilder<RequiredRegion>(reference.Inputs.Length);
        foreach (RenderFragmentReference input in reference.Inputs)
            result.Add(RestrictToSemanticCoverage(input, outputRequirement, targetDomain));
        return result.MoveToImmutable();
    }

    private static ImmutableArray<RequiredRegion> MapDestructiveBlendInput(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement)
    {
        if (reference.Inputs.Length != 1)
        {
            throw new InvalidOperationException(
                "A destructive blend command requires exactly one source input.");
        }

        return [outputRequirement.Intersect(reference.Inputs[0].Bounds)];
    }

    private static ImmutableArray<RequiredRegion> MapEffectItem(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        FilterEffectSegmentRenderFragmentPayload payload,
        Rect? targetDomain)
    {
        // A custom effect without bounds leaves its segment to the owning target domain. One that declares where it reads
        // still narrows the segment's inputs, as long as they have bounds to narrow. A segment that takes parts needs all
        // of its stream's values, which a stream input standing for several of them cannot promise.
        if (outputRequirement.IsFull
            || (reference.BoundsRequirement != RenderFragmentBoundsRequirement.Finite
                && !(payload.HasCallbackFootprint && HasFiniteBounds(reference)))
            || (payload.TakesParts && !HasOneValuePerStreamInput(reference, payload)))
        {
            return FullInputs(reference);
        }

        Rect requestedOutput = outputRequirement.Resolve(ResolveSemanticBounds(reference, targetDomain));
        var stream = new EffectItemStream(
            ResolveStreamBounds(reference, payload),
            reference.EffectiveScale.IsUnbounded ? 1 : reference.EffectiveScale.Value);
        if (!EffectItemSamplingSupport.TryResolveSampledInput(
                payload.BoundsItems,
                payload.StreamInputCount,
                requestedOutput,
                out Rect requested,
                stream))
        {
            return FullInputs(reference);
        }

        var result = ImmutableArray.CreateBuilder<RequiredRegion>(reference.Inputs.Length);
        for (int index = 0; index < reference.Inputs.Length; index++)
        {
            // A brush dependency is sampled by an opaque callback over the whole brush frame, so its
            // region cannot be narrowed by the stream's backward region.
            if (index >= payload.StreamInputCount)
            {
                result.Add(RequiredRegion.Full);
                continue;
            }

            RenderFragmentReference input = reference.Inputs[index];
            RequiredRegion required = RestrictToSemanticCoverage(input, RequiredRegion.Region(requested), targetDomain);
            // A value the segment reads nothing of still has to reach it in its place, with its complete bounds, so it
            // is asked for no more than a corner of itself.
            if (payload.TakesParts && required.IsEmpty && !input.Bounds.IsEmpty)
                required = RequiredRegion.Region(ResolveCorner(input.Bounds));

            result.Add(required);
        }

        return result.MoveToImmutable();
    }

    private static bool HasOneValuePerStreamInput(
        RenderFragmentReference reference,
        FilterEffectSegmentRenderFragmentPayload payload)
    {
        for (int index = 0; index < payload.StreamInputCount; index++)
        {
            if (reference.Inputs[index].ValueCardinality.Maximum != 1)
                return false;
        }

        return true;
    }

    private static Rect ResolveStreamBounds(
        RenderFragmentReference reference,
        FilterEffectSegmentRenderFragmentPayload payload)
    {
        Rect bounds = default;
        for (int index = 0; index < payload.StreamInputCount; index++)
            bounds = bounds.Union(reference.Inputs[index].Bounds);
        return bounds;
    }

    private static Rect ResolveCorner(Rect bounds)
        => new(bounds.Position, new Size(MathF.Min(1, bounds.Width), MathF.Min(1, bounds.Height)));

    private static bool HasFiniteBounds(RenderFragmentReference reference)
    {
        if (!RenderRectValidation.IsFiniteNonNegative(reference.Bounds))
            return false;

        foreach (RenderFragmentReference input in reference.Inputs)
        {
            if (!RenderRectValidation.IsFiniteNonNegative(input.Bounds))
                return false;
        }

        return true;
    }

    private static ImmutableArray<RequiredRegion> MapOpacityMask(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain)
    {
        var result = ImmutableArray.CreateBuilder<RequiredRegion>(reference.Inputs.Length);
        result.Add(RestrictToSemanticCoverage(reference.Inputs[0], outputRequirement, targetDomain));
        for (int index = 1; index < reference.Inputs.Length; index++)
            result.Add(RequiredRegion.Full);
        return result.MoveToImmutable();
    }

    private static RequiredRegion RestrictToSemanticCoverage(
        RenderFragmentReference input,
        RequiredRegion requirement,
        Rect? targetDomain)
    {
        RequiredRegion result = requirement.Intersect(input.Bounds);
        if (TargetWriteMetadataResolver.Resolve(input, targetDomain) is { } affected)
            result = result.Union(requirement.Intersect(affected));
        return result;
    }

    private static Rect ResolveSemanticBounds(
        RenderFragmentReference reference,
        Rect? targetDomain)
    {
        Rect result = reference.Bounds;
        if (TargetWriteMetadataResolver.Resolve(reference, targetDomain) is { } affected)
            result = result.Union(affected);
        return result;
    }

    private static ImmutableArray<RequiredRegion> MapScopeInputs(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect domain)
    {
        if (domain.Width == 0 || domain.Height == 0)
        {
            return RepeatInputs(RequiredRegion.Empty, reference.Inputs.Length);
        }

        var result = ImmutableArray.CreateBuilder<RequiredRegion>(reference.Inputs.Length);
        foreach (RenderFragmentReference input in reference.Inputs)
        {
            RequiredRegion inputRequirement = RequiredRegion.Empty;
            if (input.ContributesValuesToTarget)
            {
                inputRequirement = inputRequirement.Union(
                    outputRequirement.Intersect(input.Bounds.Intersect(domain)));
            }

            if (TargetWriteMetadataResolver.Resolve(input, domain) is { } affected)
            {
                inputRequirement = inputRequirement.Union(
                    outputRequirement.Intersect(affected.Intersect(domain)));
            }

            result.Add(inputRequirement);
        }

        return result.MoveToImmutable();
    }

    private static ImmutableArray<RequiredRegion> MapIdentityInputs(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement)
    {
        var result = ImmutableArray.CreateBuilder<RequiredRegion>(reference.Inputs.Length);
        foreach (RenderFragmentReference input in reference.Inputs)
        {
            result.Add(outputRequirement.IsFull
                ? RequiredRegion.Full
                : outputRequirement.Intersect(input.Bounds));
        }
        return result.MoveToImmutable();
    }

    private static ImmutableArray<RequiredRegion> FullInputs(RenderFragmentReference reference)
        => RepeatInputs(RequiredRegion.Full, reference.Inputs.Length);

    private static ImmutableArray<RequiredRegion> RepeatInputs(RequiredRegion region, int count)
    {
        if (count == 0)
            return [];

        ImmutableArray<RequiredRegion>.Builder builder = ImmutableArray.CreateBuilder<RequiredRegion>(count);
        for (int index = 0; index < count; index++)
            builder.Add(region);
        return builder.MoveToImmutable();
    }

    private static RequiredRegion? GetTargetAccessRequirement(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain)
    {
        return reference.Payload switch
        {
            TargetCaptureRenderFragmentPayload capture
                => MapTargetAccess(outputRequirement, capture.Description.SourceRegion, targetDomain),
            BuiltInBackdropCaptureRenderFragmentPayload capture
                => MapTargetAccess(outputRequirement, capture.Description.SourceRegion, targetDomain),
            TargetCommandRenderFragmentPayload command
                when command.Description.Access == TargetAccess.Readback
                => MapTargetAccess(RequiredRegion.Full, command.Description.AffectedRegion, targetDomain),
            TargetCommandRenderFragmentPayload command
                => MapTargetAccess(outputRequirement, command.Description.AffectedRegion, targetDomain),
            BlendRenderFragmentPayload blend
                when BlendModeRenderNode.RequiresFullTargetRegion(blend.BlendMode)
                => MapTargetAccess(outputRequirement, TargetRegion.Full, targetDomain),
            RawTargetCommandRenderFragmentPayload
                => outputRequirement.IsEmpty ? RequiredRegion.Empty : RequiredRegion.Full,
            RawTargetScopeRenderFragmentPayload
                => outputRequirement.IsEmpty ? RequiredRegion.Empty : RequiredRegion.Full,
            TargetLayerScopeRenderFragmentPayload layer
                => MapTargetAccess(outputRequirement, layer.Region, targetDomain),
            LayerRenderFragmentPayload layer
                => outputRequirement.Intersect(layer.Domain ?? reference.Bounds),
            _ => null,
        };
    }

    private static RequiredRegion MapTargetAccess(
        RequiredRegion requirement,
        TargetRegion access,
        Rect? targetDomain)
    {
        if (requirement.IsEmpty || access.Kind == TargetRegionKind.Empty)
            return RequiredRegion.Empty;
        if (access.Kind == TargetRegionKind.Full && requirement.IsFull)
            return RequiredRegion.Full;

        Rect domain = ResolveTargetRegion(access, targetDomain);
        return requirement.IsFull
            ? RequiredRegion.Region(domain)
            : requirement.Intersect(domain);
    }

    private static Rect ResolveTargetRegion(TargetRegion region, Rect? targetDomain)
        => region.TryResolve(targetDomain, out Rect resolved)
            ? resolved
            : throw new RenderTargetDomainRequiredException(
                "A target-less request with Full target access requires a finite TargetDomain.");

    private static bool UnionRequirement(
        RequiredRegion[] requirements,
        int index,
        RequiredRegion requirement)
    {
        RequiredRegion previous = GetRequirement(requirements, index);
        RequiredRegion combined = previous.Union(requirement);
        requirements[index] = combined;
        return combined != previous;
    }

    private static RequiredRegion GetRequirement(
        RequiredRegion[] requirements,
        int index)
    {
        RequiredRegion requirement = requirements[index];
        return requirement.IsInitialized ? requirement : RequiredRegion.Empty;
    }
}
