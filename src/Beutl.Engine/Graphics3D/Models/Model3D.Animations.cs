using System.Collections.Immutable;
using System.Numerics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Graphics3D.Models;

public sealed partial class Model3D
{
    /// <summary>
    /// Gets the indices of the file's animations that move a part of the model.
    /// </summary>
    internal IReadOnlyList<int> AnimatableAnimationIndices()
    {
        if (Source.Value is not { RootNode: { } root, AnimationNames: { } names } source)
            return [];

        ImmutableArray<ModelNodePlan> plans = CreateNodePlans(source, root);
        return [.. Enumerable.Range(0, names.Count).Where(index => plans.Any(plan => Moves(plan, index)))];

        static bool Moves(ModelNodePlan plan, int index) =>
            (!plan.Node.Animations.IsEmpty && plan.Node.Animations[index] != null)
            || plan.Children.Any(child => Moves(child, index));
    }

    internal bool CanApplyAnimation() => FindAnimationTargets().Count > 0;

    internal void ApplyAnimation(int index)
    {
        foreach (var (node, target) in FindAnimationTargets())
        {
            Apply(target.Position, node.Animations, static animation => animation.Position);
            Apply(target.Rotation, node.Animations, static animation => animation.Rotation);
            Apply(target.Scale, node.Animations, static animation => animation.Scale);
        }

        void Apply(
            IExpressionProperty<Vector3> property,
            ImmutableArray<ModelNodeAnimation?> animations,
            Func<ModelNodeAnimation, ImmutableArray<ModelAnimationKey>> getKeys
        )
        {
            ImmutableArray<ModelAnimationKey> keys = animations[index] is { } chosen ? getKeys(chosen) : [];
            if (!keys.IsEmpty)
            {
                var animation = new KeyFrameAnimation<Vector3>();
                foreach (ModelAnimationKey key in keys)
                {
                    animation.KeyFrames.Add(
                        new KeyFrame<Vector3>
                        {
                            KeyTime = { Value = MediaTime.FromSeconds(key.Time) },
                            Value = { Value = key.Value },
                        }
                    );
                }

                property.SetKeyFrameAnimation(animation);
            }
            else if (
                property.GetKeyFrameAnimation() is { } current
                && animations.Any(animation => animation != null && IsMadeFrom(current, getKeys(animation)))
            )
            {
                property.SetKeyFrameAnimation<Vector3>(null);
            }
        }
    }

    // Key frames that the user made or changed do not match any animation of the file.
    private static bool IsMadeFrom(KeyFrameAnimation<Vector3> animation, ImmutableArray<ModelAnimationKey> keys) =>
        !animation.UseGlobalClock.Value
        && animation.KeyFrames.OfType<KeyFrame<Vector3>>().All(keyFrame => keyFrame.Easing.Value is LinearEasing)
        && animation
            .KeyFrames.OfType<KeyFrame<Vector3>>()
            .Select(keyFrame => (keyFrame.KeyTime.Value, keyFrame.Value.Value))
            .SequenceEqual(keys.Select(key => (MediaTime.FromSeconds(key.Time), key.Value)));

    // The objects of the animated nodes. Only meshes know their node, so the groups are found as their parents.
    private Dictionary<ModelNode, Object3D> FindAnimationTargets()
    {
        var targets = new Dictionary<ModelNode, Object3D>(ReferenceEqualityComparer.Instance);
        if (Source.Value is not { RootNode: { } root, AnimationNames: not null } source)
            return targets;

        var groups = new List<Group3D>();
        var entries = new List<(MeshObject3D Child, Group3D Owner)>();
        CollectDescendants(this, groups, entries);
        var owners = new Dictionary<Object3D, Group3D>(ReferenceEqualityComparer.Instance);
        foreach (Group3D group in groups)
        {
            foreach (Object3D child in group.Children)
                owners[child] = group;
        }

        var meshes = new Dictionary<string, MeshObject3D>(StringComparer.Ordinal);
        foreach ((MeshObject3D child, _) in entries)
        {
            // Baked vertices already hold the transforms of the nodes.
            if (Origin(child) >= 0 && child.Mesh.Value is ModelMesh { IsLocal: true, SourceNode: { } node })
                meshes.TryAdd(node, child);
        }

        var path = new Stack<ModelNode>();
        foreach (ModelNodePlan plan in CreateNodePlans(source, root))
            Visit(plan);
        return targets;

        void Visit(ModelNodePlan plan)
        {
            path.Push(plan.Node);
            foreach (ModelNodePlan child in plan.Children)
                Visit(child);

            if (plan.MeshIndex >= 0 && meshes.TryGetValue(source.GetMeshNode(plan.MeshIndex), out MeshObject3D? mesh))
            {
                var objects = new List<Object3D>();
                for (Object3D current = mesh; current != this; current = owners[current])
                    objects.Add(current);

                // Another depth means that the user has put the part somewhere else.
                if (objects.Count == path.Count)
                {
                    foreach (var (node, target) in path.Zip(objects))
                    {
                        if (IsAnimated(node))
                            targets[node] = target;
                    }
                }
            }

            path.Pop();
        }
    }
}
