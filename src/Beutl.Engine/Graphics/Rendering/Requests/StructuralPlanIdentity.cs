using System.Collections.Immutable;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// Complete parameter-independent identity for one recorded request graph. Nested requests use their own
/// structural-plan cache slots and identities.
/// </summary>
internal sealed class StructuralPlanIdentity : IEquatable<StructuralPlanIdentity>
{
    private readonly RenderRequestPlanIdentity _request;
    private readonly SkslBackendBudget _shaderBudget;
    private readonly StructuralFragmentIdentity[] _fragments;
    private readonly int[] _publicationRoots;
    private readonly StructuralCacheBoundaryIdentity[] _cacheBoundaries;

    private StructuralPlanIdentity(
        RenderRequestPlanIdentity request,
        SkslBackendBudget shaderBudget,
        StructuralFragmentIdentity[] fragments,
        int[] publicationRoots,
        StructuralCacheBoundaryIdentity[] cacheBoundaries
    )
    {
        _request = request;
        _shaderBudget = shaderBudget;
        _fragments = fragments;
        _publicationRoots = publicationRoots;
        _cacheBoundaries = cacheBoundaries;
    }

    public static StructuralPlanIdentity Create(
        RenderRequestPlanIdentity request,
        RecordedRenderGraph graph,
        SkslBackendBudget shaderBudget,
        RenderCacheResolution cacheResolution
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(shaderBudget);

        ImmutableArray<RenderFragmentReference> references = graph.Fragments;
        var fragments = new StructuralFragmentIdentity[references.Length];
        for (int index = 0; index < references.Length; index++)
            fragments[index] = StructuralFragmentIdentity.Create(graph, index);

        ImmutableArray<RenderFragmentId> roots = graph.PublicationRoots;
        int[] publicationRoots = roots.Length == 0 ? [] : new int[roots.Length];
        for (int index = 0; index < roots.Length; index++)
            publicationRoots[index] = GetFragmentIndex(roots[index], graph);

        StructuralCacheBoundaryIdentity[] cacheBoundaries = CreateResolvedBoundaries(cacheResolution, graph);

        return new StructuralPlanIdentity(request, shaderBudget, fragments, publicationRoots, cacheBoundaries);
    }

    /// <summary>
    /// Whether <see cref="Create"/> would build an identity equal to this one from the same arguments. A request
    /// whose structure did not change is answered without allocating the identity it would compare.
    /// </summary>
    public bool Matches(
        RenderRequestPlanIdentity request,
        RecordedRenderGraph graph,
        SkslBackendBudget shaderBudget,
        RenderCacheResolution cacheResolution
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(shaderBudget);
        if (
            !_request.Equals(request)
            || !_shaderBudget.Equals(shaderBudget)
            || _fragments.Length != graph.Fragments.Length
        )
        {
            return false;
        }

        for (int index = 0; index < _fragments.Length; index++)
        {
            if (!_fragments[index].Matches(graph, index))
                return false;
        }

        ImmutableArray<RenderFragmentId> roots = graph.PublicationRoots;
        if (_publicationRoots.Length != roots.Length)
            return false;

        for (int index = 0; index < roots.Length; index++)
        {
            if (_publicationRoots[index] != GetFragmentIndex(roots[index], graph))
                return false;
        }

        ImmutableArray<RenderCacheDecision> decisions = cacheResolution.Decisions;
        int boundary = 0;
        for (int index = 0; index < decisions.Length; index++)
        {
            RenderCacheDecision decision = decisions[index];
            if (!IsBoundary(decision.Kind))
                continue;

            if (
                boundary == _cacheBoundaries.Length
                || !_cacheBoundaries[boundary++]
                    .Equals(
                        new StructuralCacheBoundaryIdentity(
                            GetFragmentIndex(decision.Candidate.FragmentId, graph),
                            decision.Kind
                        )
                    )
            )
            {
                return false;
            }
        }

        return boundary == _cacheBoundaries.Length;
    }

    public bool Equals(StructuralPlanIdentity? other) =>
        other is not null
        && _request.Equals(other._request)
        && _shaderBudget.Equals(other._shaderBudget)
        && _fragments.AsSpan().SequenceEqual(other._fragments)
        && _publicationRoots.AsSpan().SequenceEqual(other._publicationRoots)
        && _cacheBoundaries.AsSpan().SequenceEqual(other._cacheBoundaries);

    public override bool Equals(object? obj) => obj is StructuralPlanIdentity other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(_request);
        hash.Add(_shaderBudget);
        foreach (StructuralFragmentIdentity fragment in _fragments)
            hash.Add(fragment);
        foreach (int root in _publicationRoots)
            hash.Add(root);
        foreach (StructuralCacheBoundaryIdentity boundary in _cacheBoundaries)
            hash.Add(boundary);
        return hash.ToHashCode();
    }

    private static StructuralCacheBoundaryIdentity[] CreateResolvedBoundaries(
        RenderCacheResolution cacheResolution,
        RecordedRenderGraph graph
    )
    {
        ImmutableArray<RenderCacheDecision> decisions = cacheResolution.Decisions;
        int retained = 0;
        for (int index = 0; index < decisions.Length; index++)
        {
            if (IsBoundary(decisions[index].Kind))
                retained++;
        }

        if (retained == 0)
            return [];

        var boundaries = new StructuralCacheBoundaryIdentity[retained];
        int write = 0;
        for (int index = 0; index < decisions.Length; index++)
        {
            RenderCacheDecision decision = decisions[index];
            if (!IsBoundary(decision.Kind))
                continue;

            boundaries[write++] = new StructuralCacheBoundaryIdentity(
                GetFragmentIndex(decision.Candidate.FragmentId, graph),
                decision.Kind
            );
        }

        return boundaries;
    }

    private static bool IsBoundary(RenderCacheResolutionKind kind) =>
        kind is RenderCacheResolutionKind.Hit or RenderCacheResolutionKind.MissCapture;

    private static int GetFragmentIndex(RenderFragmentId id, RecordedRenderGraph graph)
    {
        graph.GetFragment(id);
        return checked((int)id.Value - 1);
    }
}
