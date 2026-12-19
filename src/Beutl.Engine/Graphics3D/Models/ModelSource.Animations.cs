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
    private const float PositionTolerance = 0.0005f;
    private const float ScaleTolerance = 0.001f;
    private const float RotationToleranceDegrees = 0.1f;

    private readonly record struct NodeTransform(Vector3 Scale, Quaternion Rotation, Vector3 Translation);

    private readonly record struct ChainNode(string RawName, NodeTransform Rest);

    private sealed record NodeSourceInfo(
        ModelNode Node,
        ImmutableArray<ChainNode> Chain,
        bool ParentMirrored,
        bool Mirrored,
        bool IsRoot,
        ImmutableArray<NodeSourceInfo> Children)
    {
        public bool HasMeshBelow { get; init; }
    }

    private sealed class AnimationChannelData
    {
        public required (double Time, Vector3 Value)[] PositionKeys { get; init; }
        public required (double Time, Quaternion Value)[] RotationKeys { get; init; }
        public required (double Time, Vector3 Value)[] ScaleKeys { get; init; }
    }

    private readonly record struct TrackPoint(double Time, Vector3 Value, bool Added);

    private readonly record struct QuaternionTrackPoint(double Time, Quaternion Value, bool Added);

    private static NodeTransform DecomposeRest(Matrix4x4 matrix)
    {
        if (Matrix4x4.Decompose(matrix, out Vector3 scale, out Quaternion rotation, out Vector3 translation)
            && float.IsFinite(scale.X) && float.IsFinite(scale.Y) && float.IsFinite(scale.Z)
            && float.IsFinite(translation.X) && float.IsFinite(translation.Y) && float.IsFinite(translation.Z))
        {
            return new NodeTransform(scale, NormalizeRotation(rotation), translation);
        }

        var x = new Vector3(matrix.M11, matrix.M12, matrix.M13);
        var y = new Vector3(matrix.M21, matrix.M22, matrix.M23);
        var z = new Vector3(matrix.M31, matrix.M32, matrix.M33);
        scale = new Vector3(x.Length(), y.Length(), z.Length());
        rotation = Quaternion.Identity;
        if (scale.X > 0 && scale.Y > 0 && scale.Z > 0)
        {
            var normalized = new Matrix4x4(
                x.X / scale.X, x.Y / scale.X, x.Z / scale.X, 0,
                y.X / scale.Y, y.Y / scale.Y, y.Z / scale.Y, 0,
                z.X / scale.Z, z.Y / scale.Z, z.Z / scale.Z, 0,
                0, 0, 0, 1);
            rotation = NormalizeRotation(Quaternion.CreateFromRotationMatrix(normalized));
        }

        return new NodeTransform(scale, rotation, matrix.Translation);
    }

    private static unsafe IReadOnlyList<string?>? ReadAnimationNames(Scene* scene)
    {
        if (scene->MNumAnimations == 0)
            return null;

        var names = new string?[scene->MNumAnimations];
        for (uint i = 0; i < scene->MNumAnimations; i++)
        {
            string name = scene->MAnimations[i]->MName.AsString;
            names[i] = string.IsNullOrEmpty(name) ? null : name;
        }

        return names;
    }

    private unsafe ModelNode ReadNodeAnimations(Scene* scene, NodeSourceInfo root)
    {
        int animationCount = (int)scene->MNumAnimations;
        if (animationCount == 0)
            return root.Node;

        var neededNames = new HashSet<string>(StringComparer.Ordinal);
        CollectNeededChainNames(root, neededNames);

        float modelSize = GetModelSize();
        float maxRestScale = GetMaxRestScale(root);
        Quaternion rootRotation = NormalizeRotation(Quaternion.CreateFromRotationMatrix(_toYUp));

        var animationChannels = new Dictionary<string, AnimationChannelData>?[animationCount];
        for (int animationIndex = 0; animationIndex < animationCount; animationIndex++)
        {
            AssimpAnimation* animation = scene->MAnimations[animationIndex];
            double ticksPerSecond = animation->MTicksPerSecond;
            if (ticksPerSecond == 0 || !double.IsFinite(ticksPerSecond))
                ticksPerSecond = DefaultTicksPerSecond;

            var channels = new Dictionary<string, AnimationChannelData>(StringComparer.Ordinal);
            for (uint channelIndex = 0; channelIndex < animation->MNumChannels; channelIndex++)
            {
                NodeAnim* nodeAnim = animation->MChannels[channelIndex];
                string name = nodeAnim->MNodeName.AsString;
                if (!neededNames.Contains(name) || channels.ContainsKey(name))
                    continue;

                channels.Add(name, ReadChannel(nodeAnim, ticksPerSecond));
            }

            animationChannels[animationIndex] = channels;
        }

        return AttachAnimations(
            root, animationChannels, modelSize, MathF.Max(maxRestScale, float.Epsilon), rootRotation);
    }

    private static unsafe AnimationChannelData ReadChannel(NodeAnim* channel, double ticksPerSecond)
    {
        var positionKeys = new (double Time, Vector3 Value)[channel->MNumPositionKeys];
        for (uint i = 0; i < channel->MNumPositionKeys; i++)
        {
            VectorKey key = channel->MPositionKeys[i];
            Vector3 value = key.MValue;
            positionKeys[i] = (key.MTime / ticksPerSecond, new Vector3(value.X, value.Y, value.Z));
        }

        var rotationKeys = new (double Time, Quaternion Value)[channel->MNumRotationKeys];
        // The native rotation key has no interpolation field, so its stride is smaller than the binding's struct.
        byte* rotationKeyBytes = (byte*)channel->MRotationKeys;
        const int rotationKeyStride = 24;
        for (uint i = 0; i < channel->MNumRotationKeys; i++)
        {
            byte* key = rotationKeyBytes + (i * rotationKeyStride);
            double time = *(double*)key;
            float w = *(float*)(key + 8);
            float x = *(float*)(key + 12);
            float y = *(float*)(key + 16);
            float z = *(float*)(key + 20);
            rotationKeys[i] = (time / ticksPerSecond, NormalizeRotation(new Quaternion(x, y, z, w)));
        }

        var scaleKeys = new (double Time, Vector3 Value)[channel->MNumScalingKeys];
        for (uint i = 0; i < channel->MNumScalingKeys; i++)
        {
            VectorKey key = channel->MScalingKeys[i];
            Vector3 value = key.MValue;
            scaleKeys[i] = (key.MTime / ticksPerSecond, new Vector3(value.X, value.Y, value.Z));
        }

        SortKeys(positionKeys);
        SortRotationKeys(rotationKeys);
        SortKeys(scaleKeys);

        return new AnimationChannelData
        {
            PositionKeys = positionKeys,
            RotationKeys = rotationKeys,
            ScaleKeys = scaleKeys,
        };

        static void SortKeys((double Time, Vector3 Value)[] keys)
        {
            for (int i = 1; i < keys.Length; i++)
            {
                if (keys[i].Time < keys[i - 1].Time)
                {
                    Array.Sort(keys, static (a, b) => a.Time.CompareTo(b.Time));
                    return;
                }
            }
        }

        static void SortRotationKeys((double Time, Quaternion Value)[] keys)
        {
            for (int i = 1; i < keys.Length; i++)
            {
                if (keys[i].Time < keys[i - 1].Time)
                {
                    Array.Sort(keys, static (a, b) => a.Time.CompareTo(b.Time));
                    return;
                }
            }
        }
    }

    private static void CollectNeededChainNames(NodeSourceInfo info, HashSet<string> names)
    {
        if (info.HasMeshBelow)
        {
            foreach (ChainNode chainNode in info.Chain)
                names.Add(chainNode.RawName);
        }

        foreach (NodeSourceInfo child in info.Children)
            CollectNeededChainNames(child, names);
    }

    private float GetModelSize()
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool any = false;
        foreach (var (meshMin, meshMax) in GetMeshBounds())
        {
            min = Vector3.Min(min, meshMin);
            max = Vector3.Max(max, meshMax);
            any = true;
        }

        return any ? Vector3.Distance(min, max) : 0f;
    }

    private static float GetMaxRestScale(NodeSourceInfo root)
    {
        float max = 0f;
        Visit(root);
        return max;

        void Visit(NodeSourceInfo info)
        {
            if (info.HasMeshBelow)
            {
                Vector3 scale = Vector3.One;
                foreach (ChainNode chainNode in info.Chain)
                    scale *= chainNode.Rest.Scale;
                max = MathF.Max(max, MathF.Max(MathF.Abs(scale.X), MathF.Max(MathF.Abs(scale.Y), MathF.Abs(scale.Z))));
            }

            foreach (NodeSourceInfo child in info.Children)
                Visit(child);
        }
    }

    private static ModelNode AttachAnimations(
        NodeSourceInfo info,
        Dictionary<string, AnimationChannelData>?[] animationChannels,
        float modelSize,
        float maxRestScale,
        Quaternion rootRotation)
    {
        var children = info.Children.Select(child =>
            AttachAnimations(child, animationChannels, modelSize, maxRestScale, rootRotation)).ToImmutableArray();
        int animationCount = animationChannels.Length;
        var animations = new ModelNodeAnimation?[animationCount];
        if (info.HasMeshBelow)
        {
            for (int i = 0; i < animationCount; i++)
            {
                animations[i] = BuildNodeAnimation(
                    info, animationChannels[i], modelSize, maxRestScale, rootRotation);
            }
        }

        return info.Node with
        {
            Children = children,
            Animations = animationCount == 0
                ? ImmutableArray<ModelNodeAnimation?>.Empty
                : ImmutableArray.Create(animations),
        };
    }

    private static ModelNodeAnimation? BuildNodeAnimation(
        NodeSourceInfo info,
        Dictionary<string, AnimationChannelData>? channels,
        float modelSize,
        float maxRestScale,
        Quaternion rootRotation)
    {
        if (channels is null)
            return null;

        var chainStates = new (ChainNode Chain, AnimationChannelData? Channel)[info.Chain.Length];
        bool anyChannel = false;
        for (int i = 0; i < info.Chain.Length; i++)
        {
            ChainNode chainNode = info.Chain[i];
            AnimationChannelData? channel = null;
            channels?.TryGetValue(chainNode.RawName, out channel);
            chainStates[i] = (chainNode, channel);
            anyChannel |= channel is not null;
        }

        if (!anyChannel)
            return null;

        var times = CollectKeyTimes(chainStates);
        if (times.Length == 0)
            return null;

        Vector3 restScale = Vector3.One;
        foreach (var (chain, channel) in chainStates)
        {
            Vector3 nodeScale = channel is { ScaleKeys.Length: > 0 }
                ? channel.ScaleKeys[0].Value
                : chain.Rest.Scale;
            restScale *= nodeScale;
        }

        if (info.ParentMirrored != info.Mirrored)
            restScale.X = -restScale.X;

        Vector3 signs = new(Sign(restScale.X), Sign(restScale.Y), Sign(restScale.Z));
        Quaternion dRotation = RotationOfSigns(signs);

        NodeTransform Evaluate(double time) => EvaluateNode(info, chainStates, rootRotation, signs, dRotation, time);

        Point[] positionPoints = [.. times.Select(t => new Point(t, Evaluate(t).Translation))];
        Point[] scalePoints = [.. times.Select(t => new Point(t, Evaluate(t).Scale))];
        QuaternionPoint[] rotationPoints = [.. times.Select(t => new QuaternionPoint(t, Evaluate(t).Rotation))];

        float positionLimit = PositionTolerance * modelSize;
        float scaleLimit = ScaleTolerance * maxRestScale;
        ImmutableArray<ModelAnimationKey> position = BuildVectorTrack(
            positionPoints, Evaluate, positionLimit, info.Node.Position, static (t, transform) => transform.Translation);
        ImmutableArray<ModelAnimationKey> scaleTrack = BuildVectorTrack(
            scalePoints, Evaluate, scaleLimit, info.Node.Scale, static (t, transform) => transform.Scale);
        ImmutableArray<ModelAnimationKey> rotation = BuildRotationTrack(
            rotationPoints, Evaluate, info.Node.Rotation);

        if (position.IsDefaultOrEmpty && rotation.IsDefaultOrEmpty && scaleTrack.IsDefaultOrEmpty)
            return null;

        return new ModelNodeAnimation(position, rotation, scaleTrack);

        static double[] CollectKeyTimes((ChainNode Chain, AnimationChannelData? Channel)[] states)
        {
            var allTimes = new List<double>();
            foreach (var (chain, channel) in states)
            {
                if (channel is null) continue;
                if (!IsRestOnly(channel.PositionKeys, chain.Rest.Translation, static (a, b) => Vector3.Distance(a, b) < 1e-5f))
                    allTimes.AddRange(channel.PositionKeys.Select(key => key.Time));
                if (!IsRestOnly(channel.RotationKeys, chain.Rest.Rotation, static (a, b) => MathF.Abs(Quaternion.Dot(a, b)) > 1f - 1e-6f))
                    allTimes.AddRange(channel.RotationKeys.Select(key => key.Time));
                if (!IsRestOnly(channel.ScaleKeys, chain.Rest.Scale, static (a, b) => Vector3.Distance(a, b) < 1e-5f))
                    allTimes.AddRange(channel.ScaleKeys.Select(key => key.Time));
            }

            allTimes.Sort();
            var distinct = new List<double>(allTimes.Count);
            foreach (double time in allTimes)
            {
                if (distinct.Count == 0 || time != distinct[^1])
                    distinct.Add(time);
            }

            return distinct.ToArray();
        }

        static bool IsRestOnly<T>(
            (double Time, T Value)[] keys, T rest, Func<T, T, bool> equal)
        {
            return keys.Length == 1
                && keys[0].Time == 0
                && equal(keys[0].Value, rest);
        }
    }

    private static NodeTransform EvaluateNode(
        NodeSourceInfo info,
        (ChainNode Chain, AnimationChannelData? Channel)[] chainStates,
        Quaternion rootRotation,
        Vector3 signs,
        Quaternion dRotation,
        double time)
    {
        var (chain, channel) = chainStates[0];
        NodeTransform result = channel is null
            ? chain.Rest
            : SampleChannel(channel, time, chain.Rest);
        for (int i = 1; i < chainStates.Length; i++)
        {
            var (outerChain, outerChannel) = chainStates[i];
            NodeTransform outer = outerChannel is null
                ? outerChain.Rest
                : SampleChannel(outerChannel, time, outerChain.Rest);
            Vector3 scale = result.Scale * outer.Scale;
            Quaternion rotation = NormalizeRotation(Quaternion.Concatenate(result.Rotation, outer.Rotation));
            Vector3 translation = Vector3.Transform(result.Translation * outer.Scale, outer.Rotation) + outer.Translation;
            result = new NodeTransform(scale, rotation, translation);
        }

        if (info.IsRoot)
        {
            result = new NodeTransform(
                result.Scale,
                NormalizeRotation(Quaternion.Concatenate(result.Rotation, rootRotation)),
                Vector3.Transform(result.Translation, rootRotation));
        }

        result = new NodeTransform(
            result.Scale,
            new Quaternion(result.Rotation.X, -result.Rotation.Y, -result.Rotation.Z, result.Rotation.W),
            new Vector3(result.Translation.X, -result.Translation.Y, -result.Translation.Z));

        if (info.ParentMirrored)
        {
            result = new NodeTransform(
                result.Scale,
                new Quaternion(result.Rotation.X, -result.Rotation.Y, -result.Rotation.Z, result.Rotation.W),
                new Vector3(-result.Translation.X, result.Translation.Y, result.Translation.Z));
        }

        if (info.ParentMirrored != info.Mirrored)
            result = new NodeTransform(
                new Vector3(-result.Scale.X, result.Scale.Y, result.Scale.Z),
                result.Rotation,
                result.Translation);

        result = new NodeTransform(
            result.Scale * signs,
            NormalizeRotation(Quaternion.Concatenate(dRotation, result.Rotation)),
            result.Translation);
        return result;
    }

    private static NodeTransform SampleChannel(AnimationChannelData channel, double time, NodeTransform rest)
    {
        Vector3 position = channel.PositionKeys.Length > 0
            ? SampleVector(channel.PositionKeys, time, rest.Translation)
            : rest.Translation;
        Quaternion rotation = channel.RotationKeys.Length > 0
            ? SampleQuaternion(channel.RotationKeys, time, rest.Rotation)
            : rest.Rotation;
        Vector3 scale = channel.ScaleKeys.Length > 0
            ? SampleVector(channel.ScaleKeys, time, rest.Scale)
            : rest.Scale;
        return new NodeTransform(scale, rotation, position);
    }

    private static Vector3 SampleVector((double Time, Vector3 Value)[] keys, double time, Vector3 fallback)
    {
        if (keys.Length == 0)
            return fallback;
        if (time <= keys[0].Time)
            return keys[0].Value;
        if (time >= keys[^1].Time)
            return keys[^1].Value;

        int low = 0;
        int high = keys.Length - 1;
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (keys[middle].Time <= time)
                low = middle;
            else
                high = middle;
        }

        if (keys[low].Time == time)
            return keys[low].Value;
        if (keys[high].Time == time)
            return keys[high].Value;

        double span = keys[high].Time - keys[low].Time;
        float progress = span > 0 ? (float)((time - keys[low].Time) / span) : 0f;
        return keys[low].Value + ((keys[high].Value - keys[low].Value) * progress);
    }

    private static Quaternion SampleQuaternion(
        (double Time, Quaternion Value)[] keys, double time, Quaternion fallback)
    {
        if (keys.Length == 0)
            return fallback;
        if (time <= keys[0].Time)
            return keys[0].Value;
        if (time >= keys[^1].Time)
            return keys[^1].Value;

        int low = 0;
        int high = keys.Length - 1;
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (keys[middle].Time <= time)
                low = middle;
            else
                high = middle;
        }

        if (keys[low].Time == time)
            return keys[low].Value;
        if (keys[high].Time == time)
            return keys[high].Value;

        double span = keys[high].Time - keys[low].Time;
        float progress = span > 0 ? (float)((time - keys[low].Time) / span) : 0f;
        return NormalizeRotation(Quaternion.Slerp(keys[low].Value, keys[high].Value, progress));
    }

    private readonly record struct Point(double Time, Vector3 Value);
    private readonly record struct QuaternionPoint(double Time, Quaternion Value);

    private static ImmutableArray<ModelAnimationKey> BuildVectorTrack(
        Point[] initial,
        Func<double, NodeTransform> evaluate,
        float limit,
        Vector3 rest,
        Func<double, NodeTransform, Vector3> component)
    {
        if (initial.Length == 0)
            return [];

        var points = new List<TrackPoint>(initial.Length);
        foreach (Point point in initial)
            points.Add(new TrackPoint(point.Time, point.Value, false));

        var pending = points.ToArray();
        for (int i = 0; i < pending.Length - 1; i++)
            RefineVectorInterval(pending[i], pending[i + 1], points, evaluate, component, limit);

        var kept = SimplifyVector(points, limit);
        var keys = new List<ModelAnimationKey>(kept.Count);
        foreach (int index in kept)
        {
            TrackPoint point = points[index];
            keys.Add(new ModelAnimationKey(point.Time, point.Value));
        }

        if (keys.Count > 0)
        {
            Vector3 first = keys[0].Value;
            bool constant = true;
            foreach (ModelAnimationKey key in keys)
            {
                if (Vector3.Distance(key.Value, first) > limit)
                {
                    constant = false;
                    break;
                }
            }

            if (constant)
            {
                if (Vector3.Distance(first, rest) <= limit)
                    return [];
                return [new ModelAnimationKey(keys[0].Time, first)];
            }
        }

        return [.. keys];

        static void RefineVectorInterval(
            TrackPoint start,
            TrackPoint end,
            List<TrackPoint> points,
            Func<double, NodeTransform> evaluate,
            Func<double, NodeTransform, Vector3> component,
            float limit)
        {
            if (end.Time - start.Time <= MinimumKeyDistance)
                return;

            bool good = true;
            for (int sample = 1; sample <= 3; sample++)
            {
                float fraction = sample * 0.25f;
                double time = start.Time + ((end.Time - start.Time) * fraction);
                Vector3 linear = start.Value + ((end.Value - start.Value) * fraction);
                Vector3 real = component(time, evaluate(time));
                if (Vector3.Distance(linear, real) > limit)
                {
                    good = false;
                    break;
                }
            }

            if (good)
                return;

            double middleTime = (start.Time + end.Time) * 0.5;
            if (middleTime <= start.Time || middleTime >= end.Time)
                return;
            TrackPoint middle = new(middleTime, component(middleTime, evaluate(middleTime)), true);
            int insert = points.FindIndex(p => p.Time >= middle.Time);
            if (insert < 0) insert = points.Count;
            points.Insert(insert, middle);
            RefineVectorInterval(start, middle, points, evaluate, component, limit);
            RefineVectorInterval(middle, end, points, evaluate, component, limit);
        }

        static List<int> SimplifyVector(List<TrackPoint> points, float limit)
        {
            bool[] keep = new bool[points.Count];
            keep[0] = true;
            keep[^1] = true;
            for (int i = 1; i < points.Count - 1; i++)
            {
                if (points[i].Added) keep[i] = true;
            }

            for (int i = 0; i < points.Count; i++)
            {
                if (!keep[i]) continue;
                int next = i + 1;
                while (next < points.Count && !keep[next]) next++;
                if (next < points.Count)
                    SimplifyRange(i, next);
            }

            var result = new List<int>();
            for (int i = 0; i < points.Count; i++)
            {
                if (keep[i]) result.Add(i);
            }

            return result;

            void SimplifyRange(int start, int end)
            {
                if (end - start <= 1)
                    return;

                TrackPoint a = points[start];
                TrackPoint b = points[end];
                double span = b.Time - a.Time;
                int best = -1;
                float bestError = 0f;
                for (int i = start + 1; i < end; i++)
                {
                    if (keep[i])
                        continue;
                    double fraction = span > 0 ? (points[i].Time - a.Time) / span : 0;
                    Vector3 linear = a.Value + ((b.Value - a.Value) * (float)fraction);
                    float error = Vector3.Distance(linear, points[i].Value);
                    if (error > bestError)
                    {
                        bestError = error;
                        best = i;
                    }
                }

                if (best >= 0 && bestError > limit)
                {
                    keep[best] = true;
                    SimplifyRange(start, best);
                    SimplifyRange(best, end);
                }
            }
        }
    }

    private static ImmutableArray<ModelAnimationKey> BuildRotationTrack(
        QuaternionPoint[] initial,
        Func<double, NodeTransform> evaluate,
        Vector3 restRotation)
    {
        if (initial.Length == 0)
            return [];

        var points = new List<QuaternionTrackPoint>(initial.Length);
        foreach (QuaternionPoint point in initial)
            points.Add(new QuaternionTrackPoint(point.Time, NormalizeRotation(point.Value), false));

        while (true)
        {
            Vector3[] eulers = ComputeEulers(points, restRotation, rounded: false);
            bool inserted = false;
            for (int i = 0; i < points.Count - 1; i++)
            {
                QuaternionTrackPoint start = points[i];
                QuaternionTrackPoint end = points[i + 1];
                if (end.Time - start.Time <= MinimumKeyDistance)
                    continue;
                if (!RotationIntervalOk(start, end, eulers[i], eulers[i + 1], evaluate))
                {
                    double middleTime = (start.Time + end.Time) * 0.5;
                    if (middleTime <= start.Time || middleTime >= end.Time)
                        continue;
                    points.Insert(i + 1, new QuaternionTrackPoint(
                        middleTime, NormalizeRotation(evaluate(middleTime).Rotation), true));
                    inserted = true;
                    break;
                }
            }

            if (!inserted)
                break;
        }

        Vector3[] stored = ComputeEulers(points, restRotation, rounded: true);
        var trackPoints = new List<TrackPoint>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            trackPoints.Add(new TrackPoint(points[i].Time, stored[i], points[i].Added));
        }

        var kept = SimplifyRotation(trackPoints, stored);
        var keys = new List<ModelAnimationKey>(kept.Count);
        foreach (int index in kept)
            keys.Add(new ModelAnimationKey(trackPoints[index].Time, trackPoints[index].Value));

        if (keys.Count > 0)
        {
            Vector3 first = keys[0].Value;
            bool constant = true;
            foreach (ModelAnimationKey key in keys)
            {
                Vector3 difference = key.Value - first;
                if (MathF.Abs(difference.X) > RotationToleranceDegrees
                    || MathF.Abs(difference.Y) > RotationToleranceDegrees
                    || MathF.Abs(difference.Z) > RotationToleranceDegrees)
                {
                    constant = false;
                    break;
                }
            }

            if (constant)
            {
                if (AngleDegrees(EulerToQuaternion(first), EulerToQuaternion(restRotation))
                    <= RotationToleranceDegrees)
                    return [];
                return [new ModelAnimationKey(keys[0].Time, first)];
            }
        }

        return [.. keys];

        static bool RotationIntervalOk(
            QuaternionTrackPoint start,
            QuaternionTrackPoint end,
            Vector3 startEuler,
            Vector3 endEuler,
            Func<double, NodeTransform> evaluate)
        {
            for (int sample = 1; sample <= 3; sample++)
            {
                float fraction = sample * 0.25f;
                double time = start.Time + ((end.Time - start.Time) * fraction);
                Vector3 euler = startEuler + ((endEuler - startEuler) * fraction);
                Quaternion linear = EulerToQuaternion(euler);
                Quaternion real = NormalizeRotation(evaluate(time).Rotation);
                if (AngleDegrees(linear, real) > RotationToleranceDegrees)
                    return false;
            }

            return true;
        }

        static List<int> SimplifyRotation(List<TrackPoint> points, Vector3[] orientations)
        {
            bool[] keep = new bool[points.Count];
            keep[0] = true;
            keep[^1] = true;
            for (int i = 1; i < points.Count - 1; i++)
            {
                if (points[i].Added) keep[i] = true;
            }

            for (int i = 0; i < points.Count; i++)
            {
                if (!keep[i]) continue;
                int next = i + 1;
                while (next < points.Count && !keep[next]) next++;
                if (next < points.Count)
                    SimplifyRange(i, next);
            }

            var result = new List<int>();
            for (int i = 0; i < points.Count; i++)
            {
                if (keep[i]) result.Add(i);
            }

            return result;

            void SimplifyRange(int start, int end)
            {
                if (end - start <= 1)
                    return;

                TrackPoint a = points[start];
                TrackPoint b = points[end];
                double span = b.Time - a.Time;
                int best = -1;
                float bestError = 0f;
                for (int i = start + 1; i < end; i++)
                {
                    if (keep[i])
                        continue;
                    double fraction = span > 0 ? (points[i].Time - a.Time) / span : 0;
                    Vector3 linearEuler = a.Value + ((b.Value - a.Value) * (float)fraction);
                    Quaternion linear = EulerToQuaternion(linearEuler);
                    Quaternion actual = EulerToQuaternion(orientations[i]);
                    float error = AngleDegrees(linear, actual);
                    if (error > bestError)
                    {
                        bestError = error;
                        best = i;
                    }
                }

                if (best >= 0 && bestError > RotationToleranceDegrees)
                {
                    keep[best] = true;
                    SimplifyRange(start, best);
                    SimplifyRange(best, end);
                }
            }
        }
    }

    private static Vector3[] ComputeEulers(
        List<QuaternionTrackPoint> points, Vector3 restRotation, bool rounded)
    {
        var result = new Vector3[points.Count];
        Vector3 reference = restRotation;
        for (int i = 0; i < points.Count; i++)
        {
            Vector3 value = EulerFromQuaternion(points[i].Value, reference);
            if (rounded)
                value = RoundNearInteger(value, toZero: true);
            result[i] = value;
            reference = value;
        }

        return result;
    }

    private static Quaternion EulerToQuaternion(Vector3 euler)
    {
        if (!float.IsFinite(euler.X) || !float.IsFinite(euler.Y) || !float.IsFinite(euler.Z))
            return Quaternion.Identity;
        return NormalizeRotation(Viewport3DTransformMath.EulerDegreesToQuaternion(euler));
    }

    private static Vector3 EulerFromQuaternion(Quaternion rotation, Vector3 reference)
    {
        Vector3 principal = Viewport3DTransformMath.QuaternionToEulerDegrees(rotation, Vector3.Zero);
        Vector3 first = UnwrapEuler(principal, reference);
        var alternate = new Vector3(180f - principal.X, principal.Y + 180f, principal.Z + 180f);
        Vector3 second = UnwrapEuler(alternate, reference);
        return DistanceSquared(first, reference) <= DistanceSquared(second, reference) ? first : second;

        static Vector3 UnwrapEuler(Vector3 value, Vector3 reference)
            => new(
                Viewport3DTransformMath.UnwrapAngleDegrees(value.X, reference.X),
                Viewport3DTransformMath.UnwrapAngleDegrees(value.Y, reference.Y),
                Viewport3DTransformMath.UnwrapAngleDegrees(value.Z, reference.Z));

        static float DistanceSquared(Vector3 a, Vector3 b)
        {
            Vector3 d = a - b;
            return d.X * d.X + d.Y * d.Y + d.Z * d.Z;
        }
    }

    private static float AngleDegrees(Quaternion a, Quaternion b)
    {
        double ax = a.X, ay = a.Y, az = a.Z, aw = a.W;
        double bx = b.X, by = b.Y, bz = b.Z, bw = b.W;
        double al = Math.Sqrt(ax * ax + ay * ay + az * az + aw * aw);
        double bl = Math.Sqrt(bx * bx + by * by + bz * bz + bw * bw);
        if (al == 0 || bl == 0)
            return 0f;
        double dot = Math.Abs((ax * bx + ay * by + az * bz + aw * bw) / (al * bl));
        dot = Math.Clamp(dot, 0.0, 1.0);
        return (float)(2.0 * Math.Acos(dot) * (180.0 / Math.PI));
    }

    private static Quaternion RotationOfSigns(Vector3 signs)
    {
        bool x = signs.X < 0;
        bool y = signs.Y < 0;
        bool z = signs.Z < 0;
        if (x && y && !z)
            return new Quaternion(0, 0, 1, 0);
        if (x && !y && z)
            return new Quaternion(0, 1, 0, 0);
        if (!x && y && z)
            return new Quaternion(1, 0, 0, 0);
        return Quaternion.Identity;
    }

    private static float Sign(float value) => value < 0 ? -1f : 1f;

    private static Quaternion NormalizeRotation(Quaternion value)
    {
        float lengthSquared = value.LengthSquared();
        if (!(lengthSquared > 0f) || !float.IsFinite(lengthSquared))
            return Quaternion.Identity;
        return Quaternion.Normalize(value);
    }
}
