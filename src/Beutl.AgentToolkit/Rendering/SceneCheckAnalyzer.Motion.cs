using Beutl;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    private const int MaxFindingsPerCode = 64;

    private static readonly HashSet<Type> s_allowedFilterEffects =
    [
        typeof(BlendEffect),
        typeof(Blur),
        typeof(Brightness),
        typeof(ChromaKey),
        typeof(Clipping),
        typeof(ColorGrading),
        typeof(ColorKey),
        typeof(ColorShift),
        typeof(Curves),
        typeof(DiagonalClipping),
        typeof(Dilate),
        typeof(DropShadow),
        typeof(EdgeDetection),
        typeof(Erode),
        typeof(FlatShadow),
        typeof(Gamma),
        typeof(HighContrast),
        typeof(HueRotate),
        typeof(InnerShadow),
        typeof(Invert),
        typeof(LensChromaticAberration),
        typeof(LightRays),
        typeof(Lighting),
        typeof(LumaColor),
        typeof(LumaKey),
        typeof(LutEffect),
        typeof(MosaicEffect),
        typeof(Negaposi),
        typeof(OpacityEffect),
        typeof(PartsSplitEffect),
        typeof(PathFollowEffect),
        typeof(PixelSortEffect),
        typeof(PolarCoordinates),
        typeof(RadialBlur),
        typeof(RangeAnimatorEffect),
        typeof(RepeatEffect),
        typeof(Saturate),
        typeof(Sharpen),
        typeof(SplitEffect),
        typeof(StrokeEffect),
        typeof(TextOnPathEffect),
        typeof(Threshold),
        typeof(ToneMapping),
        typeof(TransformEffect),
        typeof(Vignette),
        typeof(WaveRefraction),
    ];

    private static readonly HashSet<Type> s_allowedBrushes =
    [
        typeof(SolidColorBrush),
        typeof(LinearGradientBrush),
        typeof(RadialGradientBrush),
        typeof(ConicGradientBrush),
        typeof(ImageBrush),
        typeof(PerlinNoiseBrush),
    ];

    private (
        IReadOnlyList<SceneCheckFinding> Findings,
        IReadOnlyList<string> Warnings,
        SceneCheckMotionEasings Summary
    ) AnalyzeMotionEasings(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        IReadOnlySet<Guid> ignoreIds,
        CancellationToken cancellationToken
    )
    {
        var linearFindings = new List<SceneCheckFinding>();
        var unanimatedFindings = new List<SceneCheckFinding>();
        var warnings = new List<string>();

        var totalSegmentCount = 0;
        var totalLinearCount = 0;
        var totalCurvedCount = 0;
        var totalHoldCount = 0;
        var animatedProperties = new HashSet<string>(StringComparer.Ordinal);
        var easingCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        double minimumStillSeconds =
            double.IsFinite(options.StaticStretchMinSeconds) && options.StaticStretchMinSeconds > 0
                ? options.StaticStretchMinSeconds
                : 3.0;
        TimeRange windowRange = TimeRange.FromRange(
            scene.FromWindowTime(MediaTime.FromSeconds(windowStart)),
            scene.FromWindowTime(MediaTime.FromSeconds(windowEnd))
        );
        List<(TimeRange Range, PortalObject Portal)> portals = CollectPortals(scene);

        foreach (Element element in scene.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || ignoreIds.Contains(element.Id.Value)
                || !OverlapsWindow(scene, element, windowStart, windowEnd)
            )
            {
                continue;
            }

            List<object> objects = [.. ChildObjects.Walk(element, child => SkipMotionChild(child, ignoreIds))];
            List<MotionAnimation> animations = EnumerateMotionAnimations(element, objects);
            List<MotionSegment> segments = CollectMotionSegments(
                scene,
                element,
                animations,
                windowRange,
                cancellationToken
            );

            List<object> allObjects =
                ignoreIds.Count == 0
                    ? objects
                    : [.. ChildObjects.Walk(element, static child => SkipMotionChild(child, null))];
            List<MotionSegment> allSegments =
                ignoreIds.Count == 0
                    ? segments
                    : CollectMotionSegments(
                        scene,
                        element,
                        EnumerateMotionAnimations(element, allObjects),
                        windowRange,
                        cancellationToken
                    );

            foreach (MotionSegment segment in segments)
            {
                totalSegmentCount++;
                if (segment.Category == EasingCategory.Linear)
                    totalLinearCount++;
                else if (segment.Category == EasingCategory.Hold)
                    totalHoldCount++;
                else
                    totalCurvedCount++;

                string easingName = segment.EasingTypeName;
                easingCounts[easingName] = easingCounts.GetValueOrDefault(easingName) + 1;
                animatedProperties.Add($"{element.Id.Value:N}:{segment.OwnerId}:{segment.PropertyName}");
            }

            AddLinearEasingFinding(linearFindings, scene, element, segments);
            if (
                IsUnanimatedClipCandidate(
                    scene,
                    element,
                    allObjects,
                    allSegments,
                    portals,
                    windowRange,
                    windowStart,
                    windowEnd,
                    minimumStillSeconds,
                    cancellationToken
                )
            )
            {
                double onScreenStart = Math.Max(windowStart, scene.ToWindowTime(element.Range.Start).ToSeconds());
                double onScreenEnd = Math.Min(windowEnd, scene.ToWindowTime(element.Range.End).ToSeconds());
                double duration = Math.Max(0, onScreenEnd - onScreenStart);
                unanimatedFindings.Add(
                    new SceneCheckFinding(
                        SceneCheckCodes.UnanimatedClip,
                        element.Id.Value.ToString(),
                        null,
                        null,
                        null,
                        new SceneCheckTimeRange(Round(onScreenStart), Round(onScreenEnd)),
                        $"no moving keyframe, expression or transition for {N(duration)} s on screen",
                        $"still clips shown for at least {N(minimumStillSeconds)} s"
                    )
                );
            }
        }

        AddFindingsWithLimit(linearFindings, warnings, SceneCheckCodes.LinearEasingMajority);
        AddFindingsWithLimit(unanimatedFindings, warnings, SceneCheckCodes.UnanimatedClip);

        var findings = new List<SceneCheckFinding>(linearFindings.Count + unanimatedFindings.Count);
        findings.AddRange(linearFindings);
        findings.AddRange(unanimatedFindings);

        SceneCheckEasingUse[] easings =
        [
            .. easingCounts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SceneCheckEasingUse(pair.Key, pair.Value)),
        ];
        var summary = new SceneCheckMotionEasings(
            animatedProperties.Count,
            totalSegmentCount,
            totalLinearCount,
            totalCurvedCount,
            totalHoldCount,
            easings
        );
        return (findings, warnings, summary);
    }

    private static void AddLinearEasingFinding(
        List<SceneCheckFinding> findings,
        Scene scene,
        Element element,
        IReadOnlyList<MotionSegment> segments
    )
    {
        MotionSegment[] linear = [.. segments.Where(segment => segment.Category == EasingCategory.Linear)];
        MotionSegment[] curved = [.. segments.Where(segment => segment.Category == EasingCategory.Curved)];
        if (linear.Length == 0 || linear.Length * 2 <= linear.Length + curved.Length)
        {
            return;
        }

        MediaTime firstStart = linear.Min(segment => segment.Range.Start);
        MediaTime lastEnd = linear.Max(segment => segment.Range.End);
        double startSeconds = scene.ToWindowTime(firstStart).ToSeconds();
        double endSeconds = scene.ToWindowTime(lastEnd).ToSeconds();
        string[] ownerIds =
        [
            .. linear
                .Select(segment => segment.OwnerId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal),
        ];
        string? objectId = ownerIds.Length == 1 ? ownerIds[0] : null;

        Dictionary<string, int> propertyCounts = [];
        foreach (MotionSegment segment in linear)
        {
            propertyCounts[segment.PropertyLabel] = propertyCounts.GetValueOrDefault(segment.PropertyLabel) + 1;
        }

        (string Label, int Count)[] ordered =
        [
            .. propertyCounts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, pair.Value)),
        ];
        string detail;
        if (ordered.Length > 5)
        {
            int remaining = ordered.Length - 5;
            detail =
                string.Join(", ", ordered.Take(5).Select(item => $"{item.Label} {item.Count}"))
                + $", and {remaining} more.";
        }
        else
        {
            detail = string.Join(", ", ordered.Select(item => $"{item.Label} {item.Count}")) + ".";
        }

        int easedCount = linear.Length + curved.Length;
        findings.Add(
            new SceneCheckFinding(
                SceneCheckCodes.LinearEasingMajority,
                element.Id.Value.ToString(),
                objectId,
                null,
                null,
                new SceneCheckTimeRange(Round(startSeconds), Round(endSeconds)),
                $"{linear.Length} of {easedCount} eased segments are linear",
                "more than half of an element's eased segments",
                null,
                null,
                false,
                detail
            )
        );
    }

    private static bool IsUnanimatedClipCandidate(
        Scene scene,
        Element element,
        IReadOnlyList<object> objects,
        IReadOnlyList<MotionSegment> segments,
        IReadOnlyList<(TimeRange Range, PortalObject Portal)> portals,
        TimeRange windowRange,
        double windowStart,
        double windowEnd,
        double minimumStillSeconds,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        double onScreenStart = Math.Max(windowStart, scene.ToWindowTime(element.Range.Start).ToSeconds());
        double onScreenEnd = Math.Min(windowEnd, scene.ToWindowTime(element.Range.End).ToSeconds());
        if (onScreenEnd - onScreenStart < minimumStillSeconds - Epsilon)
        {
            return false;
        }

        if (segments.Any(segment => segment.MovesInRange))
        {
            return false;
        }

        if (!HasOnlyStillContent(element, objects, out int visualCount) || visualCount == 0)
        {
            return false;
        }

        if (HasOverlappingTransition(element, windowRange))
        {
            return false;
        }

        return !IsCoveredByPortal(portals, element, windowRange);
    }

    // Whether everything the element draws is a still drawable whose properties are values or keyframes: no
    // expression, no effect or brush that is not known to depend on its properties alone, and nothing that reads the
    // time, the audio or other layers. Such an element changes only along its keyframes. visualCount is how many
    // drawables it shows.
    private static bool HasOnlyStillContent(Element element, IReadOnlyList<object> objects, out int visualCount)
    {
        visualCount = 0;
        foreach (EngineObject obj in element.Objects)
        {
            if (!IsAllowedStillVisual(obj, ref visualCount))
            {
                return false;
            }
        }

        foreach (object item in objects)
        {
            if (item is EngineObject obj)
            {
                if (obj is IPresenter)
                {
                    return false;
                }

                if (obj is FilterEffect effect && !IsAllowedFilterEffect(effect))
                {
                    return false;
                }

                if (obj is Brush brush && !IsAllowedBrush(brush))
                {
                    return false;
                }

                foreach (IProperty property in obj.Properties)
                {
                    if (PropertyHasActiveExpression(property))
                    {
                        return false;
                    }
                }
            }
            else if (item is INodeMember member && NodeMemberHasActiveExpression(member))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedStillVisual(EngineObject obj, ref int visualCount)
    {
        if (!obj.IsEnabled.Value)
        {
            return true;
        }

        if (obj is Sound)
        {
            return true;
        }

        if (obj is PortalObject or Object3D)
        {
            return false;
        }

        if (obj is DrawableGroup group)
        {
            foreach (Drawable child in group.Children)
            {
                if (!IsAllowedStillVisual(child, ref visualCount))
                    return false;
            }

            return true;
        }

        if (obj is DrawableDecorator decorator)
        {
            foreach (Drawable child in decorator.Children)
            {
                if (!IsAllowedStillVisual(child, ref visualCount))
                    return false;
            }

            return true;
        }

        if (obj is TextBlock or Shape or SourceImage)
        {
            visualCount++;
            return true;
        }

        return false;
    }

    private static bool IsAllowedFilterEffect(FilterEffect effect)
    {
        if (!effect.IsEnabled.Value)
        {
            return true;
        }

        if (effect is IPresenter)
        {
            return false;
        }

        if (effect is FilterEffectGroup group)
        {
            foreach (FilterEffect child in group.Children)
            {
                if (!IsAllowedFilterEffect(child))
                {
                    return false;
                }
            }

            return true;
        }

        return s_allowedFilterEffects.Contains(effect.GetType());
    }

    private static bool IsAllowedBrush(Brush brush)
    {
        if (!brush.IsEnabled.Value)
        {
            return true;
        }

        return brush is not IPresenter && s_allowedBrushes.Contains(brush.GetType());
    }

    private static bool PropertyHasActiveExpression(IProperty property)
    {
        if (property is IExpressionProperty expressionProperty)
        {
            if (expressionProperty.Expression is { } expression && expression is not IKeyFrameExpression)
            {
                return true;
            }

            if (expressionProperty.HasExpression)
            {
                return true;
            }
        }

        if (property.GetPropertyAnimation() is IComponentAnimation components)
        {
            foreach (IProperty component in components.Components)
            {
                if (PropertyHasActiveExpression(component))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool NodeMemberHasActiveExpression(INodeMember member) =>
        member.Property is IExpressionPropertyAdapter expressionProperty
        && (
            expressionProperty.HasExpression
            || (expressionProperty.Expression is { } expression && expression is not IKeyFrameExpression)
        );

    private static bool HasOverlappingTransition(Element element, TimeRange windowRange)
    {
        if (ElementTransitions.GetBoundaryAtStart(element) is { } start && start.Region.Intersects(windowRange))
        {
            return true;
        }

        return ElementTransitions.GetBoundaryAtEnd(element) is { } end && end.Region.Intersects(windowRange);
    }

    // Collected once, so that a scene with many clips is not walked again for each of them.
    private static List<(TimeRange Range, PortalObject Portal)> CollectPortals(Scene scene)
    {
        var portals = new List<(TimeRange Range, PortalObject Portal)>();
        foreach (Element holder in scene.Children)
        {
            if (!holder.IsEnabled.Value || !holder.IsVisibleInOutput.Value)
                continue;

            foreach (EngineObject obj in holder.Objects)
            {
                if (obj is not PortalObject { IsEnabled.Value: true } portal)
                    continue;

                portals.Add((holder.Range, portal));

                // A transition draws its elements past their own ranges.
                if (ElementTransitions.GetBoundaryAtStart(holder) is { } start)
                    portals.Add((start.Region, portal));
                if (ElementTransitions.GetBoundaryAtEnd(holder) is { } end)
                    portals.Add((end.Region, portal));
            }
        }

        return portals;
    }

    private static bool IsCoveredByPortal(
        IReadOnlyList<(TimeRange Range, PortalObject Portal)> portals,
        Element target,
        TimeRange windowRange
    )
    {
        int targetLayer = target.ZIndex.Value;
        TimeRange checkedRange = target.Range.Intersect(windowRange);
        foreach ((TimeRange range, PortalObject portal) in portals)
        {
            if (!range.Intersects(checkedRange) || targetLayer <= portal.ZIndex.Value)
                continue;

            // An expression can make the span any length.
            if (portal.Count.HasExpression || targetLayer <= portal.ZIndex.Value + portal.Count.Value)
                return true;
        }

        return false;
    }

    private static bool SkipMotionChild(object child, IReadOnlySet<Guid>? ignoreIds)
    {
        if (child is ProjectItem)
        {
            return true;
        }

        if (child is Sound)
        {
            return true;
        }

        return child is EngineObject obj && (!obj.IsEnabled.Value || ignoreIds?.Contains(obj.Id.Value) == true);
    }

    private static List<MotionAnimation> EnumerateMotionAnimations(Element element, IReadOnlyList<object> objects)
    {
        var result = new List<MotionAnimation>();
        var visited = new HashSet<IKeyFrameAnimation>();

        foreach (object item in objects)
        {
            if (item is EngineObject obj)
            {
                TimeRange ownerRange = ResolveOwnerRange(element, obj.TimeRange.Value);
                foreach (IProperty property in obj.Properties)
                {
                    if (
                        property is IExpressionProperty { Expression: { } expression }
                        && expression is not IKeyFrameExpression
                    )
                    {
                        continue;
                    }

                    if (property.GetPropertyAnimation() is not { } propertyAnimation)
                    {
                        continue;
                    }

                    if (propertyAnimation is IComponentAnimation components)
                    {
                        foreach (IProperty component in components.Components)
                        {
                            if (
                                component is IExpressionProperty { Expression: { } componentExpression }
                                && componentExpression is not IKeyFrameExpression
                            )
                            {
                                continue;
                            }

                            if (component.GetKeyFrameAnimation() is { } animation && visited.Add(animation))
                            {
                                MediaTime offset = animation.UseGlobalClock.Value ? MediaTime.Zero : ownerRange.Start;
                                result.Add(
                                    new MotionAnimation(
                                        animation,
                                        offset,
                                        ownerRange,
                                        $"{property.Name}.{component.Name}",
                                        obj.GetType().Name,
                                        obj.Id.Value.ToString()
                                    )
                                );
                            }
                        }
                    }
                    else if (property.GetKeyFrameAnimation() is { } animation && visited.Add(animation))
                    {
                        MediaTime offset = animation.UseGlobalClock.Value ? MediaTime.Zero : ownerRange.Start;
                        result.Add(
                            new MotionAnimation(
                                animation,
                                offset,
                                ownerRange,
                                property.Name,
                                obj.GetType().Name,
                                obj.Id.Value.ToString()
                            )
                        );
                    }
                }
            }

            if (item is INodeMember member)
            {
                if (
                    member is IEnginePropertyBackedInputPort
                    || NodeMemberHasActiveExpression(member)
                    || member.Property is not IAnimatablePropertyAdapter { Animation: { } animation }
                    || !visited.Add(animation)
                )
                {
                    continue;
                }

                GraphNode? parent = member.FindHierarchicalParent<GraphNode>();
                if (parent is null)
                {
                    continue;
                }

                GraphNode owner = parent;
                TimeRange ownerRange = ResolveOwnerRange(element, owner.TimeRange.Value);
                MediaTime offset = animation.UseGlobalClock.Value ? MediaTime.Zero : ownerRange.Start;
                result.Add(
                    new MotionAnimation(
                        animation,
                        offset,
                        ownerRange,
                        member.Property!.DisplayName,
                        owner.GetType().Name,
                        owner.Id.Value.ToString()
                    )
                );
            }
        }

        return result;
    }

    private static TimeRange ResolveOwnerRange(Element element, TimeRange ownerRange) =>
        ownerRange.Duration > MediaTime.Zero ? ownerRange : element.Range;

    private static List<MotionSegment> CollectMotionSegments(
        Scene scene,
        Element element,
        IReadOnlyList<MotionAnimation> animations,
        TimeRange windowRange,
        CancellationToken cancellationToken
    )
    {
        var segments = new List<MotionSegment>();
        foreach (MotionAnimation animation in animations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IList<IKeyFrame> keyFrames = animation.Animation.KeyFrames;
            for (int index = 1; index < keyFrames.Count; index++)
            {
                IKeyFrame previous = keyFrames[index - 1];
                IKeyFrame current = keyFrames[index];
                MediaTime previousTime = previous.KeyTime.Value;
                MediaTime currentTime = current.KeyTime.Value;
                if (currentTime <= previousTime || Equals(previous.Value, current.Value))
                {
                    continue;
                }

                TimeRange segmentRange = TimeRange.FromRange(
                    animation.Offset + previousTime,
                    animation.Offset + currentTime
                );
                TimeRange visibleRange = element.Range.Intersect(animation.OwnerRange).Intersect(windowRange);
                TimeRange overlap = segmentRange.Intersect(visibleRange);
                if (overlap.Duration <= MediaTime.Zero)
                {
                    continue;
                }

                Easing? easing = current.Easing.Value;
                bool linear =
                    easing is LinearEasing
                    || (easing is SplineEasing spline && spline.X1 == spline.Y1 && spline.X2 == spline.Y2);
                EasingCategory category =
                    easing is HoldEasing ? EasingCategory.Hold
                    : linear ? EasingCategory.Linear
                    : EasingCategory.Curved;
                segments.Add(
                    new MotionSegment(
                        overlap,
                        category,
                        // A hold keeps the old value until its end, so nothing moves when it ends outside the range.
                        category != EasingCategory.Hold
                            || segmentRange.End < visibleRange.End,
                        easing?.GetType().Name ?? "Unknown",
                        animation.PropertyName,
                        animation.OwnerTypeName,
                        animation.OwnerId
                    )
                );
            }
        }

        return segments;
    }

    private static void AddFindingsWithLimit(List<SceneCheckFinding> findings, List<string> warnings, string code)
    {
        if (findings.Count > MaxFindingsPerCode)
        {
            int total = findings.Count;
            SceneCheckFinding[] ordered =
            [
                .. findings
                    .OrderBy(finding => finding.TimeRange.StartSeconds)
                    .ThenBy(finding => finding.ElementId, StringComparer.Ordinal)
                    .ThenBy(finding => finding.Code, StringComparer.Ordinal),
            ];
            findings.Clear();
            findings.AddRange(ordered.Take(MaxFindingsPerCode));
            warnings.Add(
                $"Reported the first {MaxFindingsPerCode} {code} findings by start time; {total} {code} findings were measured in total."
            );
        }
    }

    private sealed record MotionAnimation(
        IKeyFrameAnimation Animation,
        MediaTime Offset,
        TimeRange OwnerRange,
        string PropertyName,
        string OwnerTypeName,
        string OwnerId
    );

    private sealed record MotionSegment(
        TimeRange Range,
        EasingCategory Category,
        bool MovesInRange,
        string EasingTypeName,
        string PropertyName,
        string OwnerTypeName,
        string OwnerId
    )
    {
        public string PropertyLabel => $"{OwnerTypeName}.{PropertyName}";
    }

    private enum EasingCategory
    {
        Linear,
        Curved,
        Hold,
    }
}
