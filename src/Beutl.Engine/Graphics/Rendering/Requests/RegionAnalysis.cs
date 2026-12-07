using System.Collections.Immutable;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed class RegionAnalysis
{
    public RegionAnalysis(
        RenderNodeMeasurement measurement,
        Rect finalCommitBounds,
        IReadOnlyDictionary<RenderFragmentId, RequiredRegion> fragmentRequirements,
        IReadOnlyDictionary<RenderFragmentId, RequiredRegion> targetAccessRequirements,
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> metadata,
        ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures,
        bool isPreviewWorkingScaleClamped)
    {
        Measurement = measurement;
        FinalCommitBounds = finalCommitBounds;
        FragmentRequirements = fragmentRequirements;
        TargetAccessRequirements = targetAccessRequirements;
        Metadata = metadata;
        BackingTargetBackdropCaptures = backingTargetBackdropCaptures;
        IsPreviewWorkingScaleClamped = isPreviewWorkingScaleClamped;
    }

    public RenderNodeMeasurement Measurement { get; }

    public Rect FinalCommitBounds { get; }

    public IReadOnlyDictionary<RenderFragmentId, RequiredRegion> FragmentRequirements { get; }

    public IReadOnlyDictionary<RenderFragmentId, RequiredRegion> TargetAccessRequirements { get; }

    public IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> Metadata { get; }

    public ImmutableHashSet<RenderFragmentId> BackingTargetBackdropCaptures { get; }
    public bool IsPreviewWorkingScaleClamped { get; }

    public RequiredRegion GetFragmentRequirement(RenderFragmentReference reference)
        => FragmentRequirements[GetId(reference)];

    public RequiredRegion GetTargetAccessRequirement(RenderFragmentReference reference)
        => TargetAccessRequirements.TryGetValue(GetId(reference), out RequiredRegion requirement)
            ? requirement
            : RequiredRegion.Empty;

    private static RenderFragmentId GetId(RenderFragmentReference reference)
        => reference.Id
           ?? throw new InvalidOperationException("The fragment was not committed to the request graph.");
}
