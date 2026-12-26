using System.Collections.Immutable;
using System.Numerics;
using Beutl.Graphics3D.Gizmo;
using Silk.NET.Assimp;
using AssimpAnimation = Silk.NET.Assimp.Animation;

namespace Beutl.Graphics3D.Models;

public partial class ModelSource
{
    private const double DefaultTicksPerSecond = 25;
    private const double MinimumKeyDistance = 1.0 / 240.0;

    // Relative to the size of the model and to the scale of the node.
    private const float PositionTolerance = 0.0005f;
    private const float ScaleTolerance = 0.001f;
    private const float RotationToleranceDegrees = 0.1f;

    private readonly record struct NodeTransform(Vector3 Scale, Quaternion Rotation, Vector3 Translation);

    private readonly record struct ChainNode(string RawName, NodeTransform Rest);

    /// <param name="Chain">The node and the FBX pivots above it, from the node outwards.</param>
    private sealed record NodeSourceInfo(
        ModelNode Node,
        ImmutableArray<ChainNode> Chain,
        bool ParentMirrored,
        bool Mirrored,
        bool IsRoot,
        bool HasMeshBelow,
        ImmutableArray<NodeSourceInfo> Children
    );

    private sealed record AnimationChannel(
        (double Time, Vector3 Value)[] Position,
        (double Time, Quaternion Value)[] Rotation,
        (double Time, Vector3 Value)[] Scale
    );

    private static NodeTransform DecomposeRest(Matrix4x4 matrix)
    {
        Matrix4x4.Decompose(matrix, out Vector3 scale, out Quaternion rotation, out Vector3 translation);
        return new NodeTransform(scale, rotation, translation);
    }

    private static unsafe IReadOnlyList<string?>? ReadAnimationNames(Scene* scene)
    {
        if (scene->MNumAnimations == 0)
            return null;

        var names = new string?[scene->MNumAnimations];
        for (int i = 0; i < names.Length; i++)
        {
            string name = scene->MAnimations[i]->MName.AsString;
            names[i] = string.IsNullOrWhiteSpace(name) ? null : name;
        }

        return names;
    }

    private unsafe ModelNode ReadNodeAnimations(Assimp assimp, Scene* scene, NodeSourceInfo root)
    {
        if (scene->MNumAnimations == 0)
            return root.Node;

        // Only what moves a mesh is read, so that the joints of a skeleton cost nothing.
        var names = new HashSet<string>(StringComparer.Ordinal);
        CollectAnimatableNames(root, names);
        // A channel knows its node only by the name, so it could belong to any node with that name.
        names.ExceptWith(
            GetNames(root)
                .GroupBy(name => name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToArray()
        );

        // .NET loads version 6 of the library on Windows and version 5 elsewhere, whose rotation keys lack the
        // interpolation that the binding declares.
        int rotationKeySize = assimp.GetVersionMajor() >= 6 ? sizeof(QuatKey) : sizeof(double) + sizeof(Quaternion);
        var animations = new Dictionary<string, AnimationChannel>[scene->MNumAnimations];
        for (int i = 0; i < animations.Length; i++)
        {
            AssimpAnimation* animation = scene->MAnimations[i];
            double ticksPerSecond = animation->MTicksPerSecond > 0 ? animation->MTicksPerSecond : DefaultTicksPerSecond;
            animations[i] = new Dictionary<string, AnimationChannel>(StringComparer.Ordinal);
            for (uint j = 0; j < animation->MNumChannels; j++)
            {
                NodeAnim* channel = animation->MChannels[j];
                string name = channel->MNodeName.AsString;
                if (names.Contains(name))
                    animations[i].TryAdd(name, ReadChannel(channel, ticksPerSecond, rotationKeySize));
            }
        }

        (Vector3 Min, Vector3 Max)[] bounds = [.. GetMeshBounds()];
        float modelSize =
            bounds.Length == 0
                ? 0f
                : Vector3.Distance(
                    bounds.Select(mesh => mesh.Min).Aggregate(Vector3.Min),
                    bounds.Select(mesh => mesh.Max).Aggregate(Vector3.Max)
                );
        return AttachAnimations(root, animations, modelSize, Quaternion.CreateFromRotationMatrix(_toYUp));
    }

    private static IEnumerable<string> GetNames(NodeSourceInfo info) =>
        info.Chain.Select(node => node.RawName).Concat(info.Children.SelectMany(GetNames));

    private static void CollectAnimatableNames(NodeSourceInfo info, HashSet<string> names)
    {
        if (!info.HasMeshBelow)
            return;

        foreach (ChainNode node in info.Chain)
            names.Add(node.RawName);
        foreach (NodeSourceInfo child in info.Children)
            CollectAnimatableNames(child, names);
    }

    private static unsafe AnimationChannel ReadChannel(NodeAnim* channel, double ticksPerSecond, int rotationKeySize)
    {
        // A broken file can hold times and values that are not finite, which no key frame could follow.
        var rotation = new List<(double Time, Quaternion Value)>();
        for (uint i = 0; i < channel->MNumRotationKeys; i++)
        {
            var key = (QuatKey*)((byte*)channel->MRotationKeys + (i * (nuint)rotationKeySize));
            AssimpQuaternion* value = &key->MValue;
            var quaternion = new Quaternion(value->X, value->Y, value->Z, value->W);
            double time = key->MTime / ticksPerSecond;
            if (double.IsFinite(time) && float.IsFinite(quaternion.LengthSquared()) && quaternion.LengthSquared() > 0)
                rotation.Add((time, Quaternion.Normalize(quaternion)));
        }

        return new AnimationChannel(
            ReadKeys(channel->MPositionKeys, channel->MNumPositionKeys),
            [.. rotation],
            ReadKeys(channel->MScalingKeys, channel->MNumScalingKeys)
        );

        (double Time, Vector3 Value)[] ReadKeys(VectorKey* keys, uint count)
        {
            var result = new List<(double Time, Vector3 Value)>();
            for (uint i = 0; i < count; i++)
            {
                double time = keys[i].MTime / ticksPerSecond;
                if (double.IsFinite(time) && float.IsFinite(keys[i].MValue.LengthSquared()))
                    result.Add((time, keys[i].MValue));
            }

            return [.. result];
        }
    }

    /// <param name="size">The size of the model in the space of the parent.</param>
    private static ModelNode AttachAnimations(
        NodeSourceInfo info,
        Dictionary<string, AnimationChannel>[] animations,
        float size,
        Quaternion toYUp
    )
    {
        if (!info.HasMeshBelow)
            return info.Node;

        Vector3 scale = Vector3.Abs(info.Node.Scale);
        float largest = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z));
        float childSize = largest > 0 ? size / largest : size;
        return info.Node with
        {
            Children = [.. info.Children.Select(child => AttachAnimations(child, animations, childSize, toYUp))],
            Animations = [.. animations.Select(channels => CreateNodeAnimation(info, channels, size, toYUp))],
        };
    }

    private static ModelNodeAnimation? CreateNodeAnimation(
        NodeSourceInfo info,
        Dictionary<string, AnimationChannel> channels,
        float size,
        Quaternion toYUp
    )
    {
        AnimationChannel?[] chain = [.. info.Chain.Select(node => channels.GetValueOrDefault(node.RawName))];
        double[] times =
        [
            .. chain
                .OfType<AnimationChannel>()
                .SelectMany(channel =>
                    channel
                        .Position.Select(key => key.Time)
                        .Concat(channel.Rotation.Select(key => key.Time))
                        .Concat(channel.Scale.Select(key => key.Time))
                )
                .Distinct()
                .Order(),
        ];
        if (times.Length == 0)
            return null;

        // A scale with two negative signs is a half turn, which the import puts into the rotation.
        Vector3 signs = Signs(Sample(info, chain, times[0], toYUp).Scale);
        if (signs.X * signs.Y * signs.Z < 0)
            signs = Vector3.One;
        Quaternion halfTurn = signs switch
        {
            { X: > 0, Y: < 0 } => new Quaternion(1, 0, 0, 0),
            { Y: > 0, X: < 0 } => new Quaternion(0, 1, 0, 0),
            { Z: > 0, X: < 0 } => new Quaternion(0, 0, 1, 0),
            _ => Quaternion.Identity,
        };

        Vector3[] scales = [.. times.Select(time => Vector3.Abs(Sample(info, chain, time, toYUp).Scale))];
        float largestScale = scales.Max(scale => MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)));
        var result = new ModelNodeAnimation(
            FitTrack(times, info.Node.Position, PositionTolerance * size, Vector3.Distance, (time, _) =>
                Sample(info, chain, time, toYUp).Translation
            ),
            [
                .. FitTrack(times, info.Node.Rotation, RotationToleranceDegrees, AngleBetween, (time, near) =>
                        ToEulerDegrees(
                            Quaternion.Concatenate(halfTurn, Sample(info, chain, time, toYUp).Rotation),
                            near
                        )
                    )
                    .Select(key => key with { Value = RoundNearInteger(key.Value, toZero: true) }),
            ],
            FitTrack(times, info.Node.Scale, ScaleTolerance * largestScale, Vector3.Distance, (time, _) =>
                Sample(info, chain, time, toYUp).Scale * signs
            )
        );
        return result.IsEmpty ? null : result;

        static Vector3 Signs(Vector3 value) => new(value.X < 0 ? -1 : 1, value.Y < 0 ? -1 : 1, value.Z < 0 ? -1 : 1);
    }

    // The transform of the object at a time, as ReadNode makes it from the matrix at rest. It does without matrices,
    // because one with a scale of 0 cannot be taken apart again.
    private static NodeTransform Sample(NodeSourceInfo info, AnimationChannel?[] chain, double time, Quaternion toYUp)
    {
        var (scale, rotation, translation) = (Vector3.One, Quaternion.Identity, Vector3.Zero);
        for (int i = 0; i < chain.Length; i++)
        {
            NodeTransform outer = info.Chain[i].Rest;
            if (chain[i] is { } channel)
            {
                outer = new NodeTransform(
                    Interpolate(channel.Scale, time, outer.Scale, Vector3.Lerp),
                    Interpolate(channel.Rotation, time, outer.Rotation, Quaternion.Slerp),
                    Interpolate(channel.Position, time, outer.Translation, Vector3.Lerp)
                );
            }

            scale *= outer.Scale;
            rotation = Quaternion.Concatenate(rotation, outer.Rotation);
            translation = Vector3.Transform(translation * outer.Scale, outer.Rotation) + outer.Translation;
        }

        if (info.IsRoot)
        {
            rotation = Quaternion.Concatenate(rotation, toYUp);
            translation = Vector3.Transform(translation, toYUp);
        }

        translation = CoordinateSystem3D.FromYUp(translation);
        // The change of axes and the mirroring of the parent turn the rotation in the same way, so both cancel out.
        if (info.ParentMirrored)
            translation.X = -translation.X;
        else
            rotation = new Quaternion(rotation.X, -rotation.Y, -rotation.Z, rotation.W);
        if (info.ParentMirrored != info.Mirrored)
            scale.X = -scale.X;
        return new NodeTransform(scale, Quaternion.Normalize(rotation), translation);
    }

    private static T Interpolate<T>(
        (double Time, T Value)[] keys,
        double time,
        T rest,
        Func<T, T, float, T> interpolate
    )
    {
        if (keys.Length == 0)
            return rest;

        int next = 0;
        int end = keys.Length;
        while (next < end)
        {
            int middle = (next + end) / 2;
            if (keys[middle].Time < time)
                next = middle + 1;
            else
                end = middle;
        }

        if (next == keys.Length)
            return keys[^1].Value;
        if (next == 0 || keys[next].Time == time)
            return keys[next].Value;
        (double Time, T Value) previous = keys[next - 1];
        return interpolate(
            previous.Value,
            keys[next].Value,
            (float)((time - previous.Time) / (keys[next].Time - previous.Time))
        );
    }

    /// <summary>
    /// Finds key frames whose straight lines follow <paramref name="sample"/>, or none when it stays at
    /// <paramref name="rest"/>.
    /// </summary>
    /// <param name="sample">The value at a time. Angles come back as the turn nearest to the given ones.</param>
    private static ImmutableArray<ModelAnimationKey> FitTrack(
        double[] times,
        Vector3 rest,
        float tolerance,
        Func<Vector3, Vector3, float> difference,
        Func<double, Vector3, Vector3> sample
    )
    {
        // Both steps may add up to the tolerance. Between the keys of a baked animation there is little to add.
        float addTolerance = tolerance * 0.25f;
        float removeTolerance = tolerance * 0.75f;
        var keys = new List<ModelAnimationKey> { new(times[0], sample(times[0], rest)) };
        foreach (double time in times.AsSpan(1))
            AddUntil(time);

        if (keys.TrueForAll(key => Vector3.Distance(key.Value, keys[0].Value) <= tolerance))
            return Single(keys[0]);

        var kept = new SortedSet<int> { 0, keys.Count - 1 };
        var ranges = new Stack<(int Start, int End)>([(0, keys.Count - 1)]);
        while (ranges.TryPop(out (int Start, int End) range))
        {
            int farthest = 0;
            float distance = removeTolerance;
            for (int i = range.Start + 1; i < range.End; i++)
            {
                float current = difference(Between(keys[range.Start], keys[range.End], keys[i].Time), keys[i].Value);
                if (current > distance)
                    (farthest, distance) = (i, current);
            }

            if (farthest == 0)
                continue;
            kept.Add(farthest);
            ranges.Push((range.Start, farthest));
            ranges.Push((farthest, range.End));
        }

        // The first and the last value are held anyway.
        List<ModelAnimationKey> result = [.. kept.Select(index => keys[index])];
        while (result.Count > 1 && result[0].Value == result[1].Value)
            result.RemoveAt(0);
        while (result.Count > 1 && result[^1].Value == result[^2].Value)
            result.RemoveAt(result.Count - 1);
        return result.Count == 1 ? Single(result[0]) : [.. result];

        ImmutableArray<ModelAnimationKey> Single(ModelAnimationKey key) =>
            difference(key.Value, rest) <= tolerance ? [] : [key];

        void AddUntil(double time)
        {
            ModelAnimationKey start = keys[^1];
            var end = new ModelAnimationKey(time, sample(time, start.Value));
            double length = time - start.Time;
            double middle = start.Time + (length / 2);
            // The middle of two very late times can round to one of them.
            if (
                length > MinimumKeyDistance
                && middle > start.Time
                && middle < time
                && !(IsStraight(0.25) && IsStraight(0.5) && IsStraight(0.75))
            )
            {
                AddUntil(middle);
                AddUntil(time);
            }
            else
            {
                keys.Add(end);
            }

            bool IsStraight(double position)
            {
                double at = start.Time + (length * position);
                Vector3 value = Between(start, end, at);
                return difference(value, sample(at, value)) <= addTolerance;
            }
        }

        static Vector3 Between(ModelAnimationKey start, ModelAnimationKey end, double time) =>
            Vector3.Lerp(start.Value, end.Value, (float)((time - start.Time) / (end.Time - start.Time)));
    }

    private static float AngleBetween(Vector3 eulerDegrees, Vector3 other)
    {
        Quaternion difference = Quaternion.Concatenate(
            Viewport3DTransformMath.EulerDegreesToQuaternion(eulerDegrees),
            Quaternion.Conjugate(Viewport3DTransformMath.EulerDegreesToQuaternion(other))
        );
        // The arc cosine of W alone is too coarse for small angles.
        float sine = new Vector3(difference.X, difference.Y, difference.Z).Length();
        return 2f * MathF.Atan2(sine, MathF.Abs(difference.W)) * (180f / MathF.PI);
    }

    // An orientation has two sets of angles, apart from full turns. Past a pitch of 90 degrees the other one goes on.
    private static Vector3 ToEulerDegrees(Quaternion rotation, Vector3 near)
    {
        Vector3 angles = Viewport3DTransformMath.QuaternionToEulerDegrees(rotation, near);
        var other = new Vector3(
            Viewport3DTransformMath.UnwrapAngleDegrees(180f - angles.X, near.X),
            Viewport3DTransformMath.UnwrapAngleDegrees(angles.Y + 180f, near.Y),
            Viewport3DTransformMath.UnwrapAngleDegrees(angles.Z + 180f, near.Z)
        );
        return Vector3.DistanceSquared(angles, near) <= Vector3.DistanceSquared(other, near) ? angles : other;
    }
}
