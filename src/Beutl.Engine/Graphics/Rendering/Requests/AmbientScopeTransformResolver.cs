using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// Resolves every scope whose transform is defined against the ambient transform (Append/Set) into the
/// input-space scope that reaches the same destination. Runs top-down over the finished graph because recording
/// is bottom-up; running it again is idempotent.
/// </summary>
internal static class AmbientScopeTransformResolver
{
    public static void Resolve(IReadOnlyList<RenderFragmentReference> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (roots.Count == 0)
            return;

        int maxId = 0;
        for (int i = 0; i < roots.Count; i++)
        {
            if (roots[i].Id is { } id && (int)id.Value > maxId)
                maxId = (int)id.Value;
        }

        bool[]? visitedIdentity = maxId > 0 ? new bool[maxId] : null;
        HashSet<VisitedAmbient>? visitedNonIdentity = null;
        Dictionary<RenderFragmentReference, Matrix>? resolved = null;
        for (int i = 0; i < roots.Count; i++)
            Visit(
                roots[i],
                Matrix.Identity,
                isIdentity: true,
                ref visitedIdentity,
                ref visitedNonIdentity,
                ref resolved
            );
    }

    private static void Visit(
        RenderFragmentReference reference,
        Matrix ambient,
        bool isIdentity,
        ref bool[]? visitedIdentity,
        ref HashSet<VisitedAmbient>? visitedNonIdentity,
        ref Dictionary<RenderFragmentReference, Matrix>? resolved
    )
    {
        // A fragment reachable twice under one ambient resolves to one answer, and a shared fragment reached
        // under two of them has to be walked under both: what its own descendants compose against differs.
        if (
            isIdentity
            && visitedIdentity is not null
            && reference.Id is { } id
            && (uint)((int)id.Value - 1) < (uint)visitedIdentity.Length
        )
        {
            int idx = (int)id.Value - 1;
            if (visitedIdentity[idx])
                return;
            visitedIdentity[idx] = true;
        }
        else
        {
            visitedNonIdentity ??= [];
            if (!visitedNonIdentity.Add(new VisitedAmbient(reference, ambient)))
                return;
        }

        Matrix inputAmbient = ambient;
        bool nextIsIdentity = isIdentity;
        if (
            reference.Payload is TargetScopeRenderFragmentPayload payload
            && payload.Description.AmbientTransform is { } declaration
        )
        {
            Matrix effective = declaration.Resolve(ambient);
            if (declaration.DependsOnAmbient)
            {
                // A fragment holds one description, so a scope shared by consumers that contribute the same
                // ambient resolves once and answers both. Two ambients have no such answer, and overwriting
                // the first would hand one consumer the other's matrix without a word.
                resolved ??= new Dictionary<RenderFragmentReference, Matrix>(ReferenceEqualityComparer.Instance);
                if (resolved.TryGetValue(reference, out Matrix previous) && previous != ambient)
                {
                    throw new InvalidOperationException(
                        "A scope whose transform is defined against the ambient transform - "
                            + "TransformOperator.Append or TransformOperator.Set - was reached under two different "
                            + "ambient transforms, and one scope resolves to one matrix. Record the subtree once "
                            + "per consumer, or express the scope with TransformOperator.Prepend, which is stated "
                            + "in its input's own space and needs no ambient."
                    );
                }

                resolved[reference] = ambient;
                reference.ApplyResolvedPayload(
                    new TargetScopeRenderFragmentPayload(
                        RenderScopeAmbientTransform.CreateScope(
                            declaration,
                            effective,
                            payload.Description.BuiltInBackdropCapturesBackingTarget
                        )
                    )
                );
            }

            inputAmbient = RenderScopeAmbientTransform.Compose(effective, ambient);
            nextIsIdentity = inputAmbient.IsIdentity;
        }

        ImmutableArray<RenderFragmentReference> inputs = reference.Inputs;
        for (int i = 0; i < inputs.Length; i++)
            Visit(inputs[i], inputAmbient, nextIsIdentity, ref visitedIdentity, ref visitedNonIdentity, ref resolved);
    }

    private readonly record struct VisitedAmbient(RenderFragmentReference Reference, Matrix Ambient)
    {
        public bool Equals(VisitedAmbient other) =>
            ReferenceEquals(Reference, other.Reference) && Ambient == other.Ambient;

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Reference), Ambient);
    }
}
