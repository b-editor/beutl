using System.Collections.Immutable;
using System.Numerics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Graphics3D.Models;

public sealed partial class Model3D
{
    internal bool CanApplyAnimation()
    {
        if (Source.Value is not { } source || source.RootNode is not { } root)
            return false;
        return FindTargets(source, root).Count > 0;
    }

    internal IReadOnlyList<int> AnimatableAnimationIndices()
    {
        if (Source.Value is not { } source || source.RootNode is not { } root
            || source.AnimationNames is not { } names || names.Count == 0)
            return [];

        ImmutableArray<ModelNodePlan> plans = CreateNodePlans(source, root);
        var indices = new List<int>();
        for (int i = 0; i < names.Count; i++)
        {
            if (PlanHasAnimation(plans, i))
                indices.Add(i);
        }

        return indices;
    }

    internal void ApplyAnimation(int index)
    {
        if (Source.Value is not { } source || source.RootNode is not { } root
            || source.AnimationNames is not { } names || (uint)index >= (uint)names.Count)
            return;

        foreach (var (node, obj) in FindTargets(source, root))
        {
            ModelNodeAnimation? entry = GetAnimation(node, index);
            ApplyAnimationTrack(
                obj.Position,
                entry?.Position ?? default,
                HasOtherTrack(node, index, static animation => animation.Position));
            ApplyAnimationTrack(
                obj.Rotation,
                entry?.Rotation ?? default,
                HasOtherTrack(node, index, static animation => animation.Rotation));
            ApplyAnimationTrack(
                obj.Scale,
                entry?.Scale ?? default,
                HasOtherTrack(node, index, static animation => animation.Scale));
        }
    }

    private static bool PlanHasAnimation(ImmutableArray<ModelNodePlan> plans, int index)
    {
        foreach (ModelNodePlan plan in plans)
        {
            if (HasAnimation(plan.Node, index) || PlanHasAnimation(plan.Children, index))
                return true;
        }

        return false;
    }

    private static bool HasAnimation(ModelNode node, int index)
        => !node.Animations.IsDefaultOrEmpty
            && (uint)index < (uint)node.Animations.Length
            && node.Animations[index] is not null;

    private static ModelNodeAnimation? GetAnimation(ModelNode node, int index)
        => !node.Animations.IsDefaultOrEmpty && (uint)index < (uint)node.Animations.Length
            ? node.Animations[index]
            : null;

    private static bool HasOtherTrack(
        ModelNode node, int index, Func<ModelNodeAnimation, ImmutableArray<ModelAnimationKey>> track)
    {
        if (node.Animations.IsDefaultOrEmpty)
            return false;
        for (int i = 0; i < node.Animations.Length; i++)
        {
            if (i == index || node.Animations[i] is not { } animation)
                continue;
            if (!track(animation).IsDefaultOrEmpty)
                return true;
        }

        return false;
    }

    private static void ApplyAnimationTrack(
        IExpressionProperty<Vector3> property,
        ImmutableArray<ModelAnimationKey> track,
        bool hasOtherTrack)
    {
        if (!track.IsDefaultOrEmpty)
        {
            var animation = new KeyFrameAnimation<Vector3> { UseGlobalClock = { Value = false } };
            foreach (ModelAnimationKey key in track)
            {
                animation.KeyFrames.Add(new KeyFrame<Vector3>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(key.Time) },
                    Value = { Value = key.Value },
                    Easing = { Value = new LinearEasing() },
                });
            }

            property.SetKeyFrameAnimation(animation);
        }
        else if (hasOtherTrack)
        {
            property.SetKeyFrameAnimation<Vector3>(null);
        }
    }

    private Dictionary<ModelNode, Object3D> FindTargets(ModelSource source, ModelNode root)
    {
        var targets = new Dictionary<ModelNode, Object3D>(ReferenceEqualityComparer.Instance);
        ImmutableArray<ModelNodePlan> plans = CreateNodePlans(source, root);
        if (plans.IsDefaultOrEmpty)
            return targets;

        var parents = new Dictionary<Object3D, Group3D>(ReferenceEqualityComparer.Instance);
        IndexChildren(this);
        var path = new List<ModelNodePlan>();
        foreach (ModelNodePlan plan in plans)
            VisitPlan(plan, path);
        return targets;

        void IndexChildren(Group3D group)
        {
            foreach (Object3D child in group.Children)
            {
                parents[child] = group;
                if (child is Group3D childGroup and not Model3D)
                    IndexChildren(childGroup);
            }
        }

        void VisitPlan(ModelNodePlan plan, List<ModelNodePlan> ancestors)
        {
            ancestors.Add(plan);
            if (plan.MeshIndex >= 0)
            {
                VisitMesh(plan, ancestors);
            }
            else
            {
                foreach (ModelNodePlan child in plan.Children)
                    VisitPlan(child, ancestors);
            }

            ancestors.RemoveAt(ancestors.Count - 1);
        }

        void VisitMesh(ModelNodePlan meshPlan, List<ModelNodePlan> ancestors)
        {
            string sourceNode = source.GetMeshNode(meshPlan.MeshIndex);
            Object3D? sceneMesh = null;
            foreach (Object3D candidate in parents.Keys)
            {
                if (candidate is MeshObject3D meshObject
                    && meshObject.Mesh.Value is ModelMesh mesh
                    && mesh.IsLocal
                    && mesh.SourceChildId == meshObject.Id.Value
                    && mesh.SourceNode == sourceNode)
                {
                    sceneMesh = meshObject;
                    break;
                }
            }

            if (sceneMesh is null)
                return;

            var scenePath = new List<Object3D>();
            Object3D? current = sceneMesh;
            while (current is not null && current != this)
            {
                scenePath.Add(current);
                if (!parents.TryGetValue(current, out Group3D? parent))
                {
                    scenePath.Clear();
                    break;
                }

                current = parent;
            }

            if (current != this || scenePath.Count != ancestors.Count)
                return;

            for (int i = 0; i < scenePath.Count; i++)
                targets[ancestors[ancestors.Count - 1 - i].Node] = scenePath[i];
        }
    }
}
