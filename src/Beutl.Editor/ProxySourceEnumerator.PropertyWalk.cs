using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics3D.Textures;
using Beutl.IO;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

public static partial class ProxySourceEnumerator
{
    private static IEnumerable<FileSourceUse> EnumeratePropertyFileSources(
        EngineObject obj, TimeRange? localRange = null, bool skipDisabledElements = false, HashSet<EngineObject>? visitedValues = null,
        TimeRange? sceneWindow = null, ObjectWalkContext? walkContext = null)
    {
        visitedValues ??= new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);

        foreach (IProperty property in obj.Properties)
        {
            // Connected nested inputs override this exact property, including its base, animation,
            // and object subtree. The upstream node contributes the effective sources instead.
            if (walkContext?.ConnectedNodeInputs?.Contains(property) == true) continue;
            var deinterlace = GetVideoSettings(property);
            // IExpressionProperty.Evaluate evaluates an expression ahead of the animation/current value, so a
            // reference-expression pointing at a file source is what the render opens. Resolve it (no
            // evaluation — just id/path lookup) and report its sources. StringExpressions are arbitrary
            // C# and are not evaluated here.
            foreach (FileSourceUse source in EnumerateExpressionFileSources(obj, (property as IExpressionProperty)?.Expression, localRange, skipDisabledElements, visitedValues, sceneWindow, walkContext: walkContext))
                yield return source with { Deinterlace = deinterlace ?? source.Deinterlace };

            // When an expression is present, Evaluate takes the expression branch and never samples the
            // base value or the animation, so in a windowed pass (which mirrors what the render opens)
            // they must not block export. Without a window (proxy/badge scan) keep them, since an
            // unresolvable expression is not something the scanner can follow.
            bool expressionOverrides = localRange is not null && HasActiveExpression(property, walkContext);

            // A property animated by >=1 keyframe is sampled from its animation, never its base
            // Value, so when range-filtering to a render window the base must not block export —
            // its file is never opened. Without a window (proxy/badge scan) keep the base too.
            bool baseOverridden = localRange is not null && (expressionOverrides || AnimationSuppliesValue(property.GetKeyFrameAnimation()));
            if (!baseOverridden)
            {
                foreach (FileSourceUse source in EnumeratePropertyValueFileSources(property.Value, localRange, skipDisabledElements, visitedValues, walkContext))
                    yield return source with { Deinterlace = deinterlace ?? source.Deinterlace };
                foreach (FileSourceUse source in EnumerateListFileSources(
                             obj, property.Value as System.Collections.IList, localRange, skipDisabledElements, visitedValues, walkContext))
                    yield return source;
            }

            // Rendering (and the proxy scanner) consume animated file-source values too, so media
            // referenced only from keyframes must be enumerated as well — unless an expression overrides
            // the animation entirely in a windowed pass.
            if (!expressionOverrides)
            {
                foreach (FileSourceUse animated in EnumerateAnimatedFileSources(property.GetKeyFrameAnimation(), localRange, skipDisabledElements, visitedValues, sceneWindow, walkContext))
                    yield return animated with { Deinterlace = deinterlace ?? animated.Deinterlace };
            }
        }
    }

    // The objects of a 3D scene, the drawables that a 3D object shows, or the parameters of a script. The groups have walks of
    // their own, and a caller without a context goes through the hierarchy itself.
    private static IEnumerable<FileSourceUse> EnumerateListFileSources(
        EngineObject owner, System.Collections.IList? list, TimeRange? localRange, bool skipDisabledElements,
        HashSet<EngineObject> visitedValues, ObjectWalkContext? walkContext)
    {
        if (list is null || walkContext is not { ConnectedNodeInputs: null }
            || owner is DrawableGroup or DrawableDecorator or SoundGroup or FilterEffectGroup)
        {
            yield break;
        }

        foreach (EngineObject item in list.OfType<EngineObject>())
        {
            // A script reads its parameters whether they are on or off.
            bool skipsDisabled = skipDisabledElements && item is not ScriptParameter;
            if (skipsDisabled && !item.IsEnabled.Value)
                continue;

            IEnumerable<FileSourceUse> sources = item is not Drawable drawable
                ? EnumeratePropertyValueFileSources(item, localRange, skipsDisabled, visitedValues, walkContext)
                : walkContext.VisitedTargets.Add(drawable) ? EnumerateObjectFileSources(drawable, walkContext, skipDisabledElements, localRange) : [];
            foreach (FileSourceUse source in sources)
                yield return source;
        }
    }

    private static bool HasActiveExpression(IProperty property, ObjectWalkContext? context)
        // Discovery may run before GraphSnapshot removes a rejected connection's generated
        // expression. Its stored value/animation is already the effective fallback in that case.
        => property is IExpressionProperty { Expression: { } expression and not IKeyFrameAnimation }
           && (expression is not INodePortExpression
               || context?.ConnectedNodeInputs?.Contains(property) != false);

    // An EngineObject value holds nested file sources, so recurse, except for the types that have their own
    // guarded walks (Drawable, SceneSound, Scene, Element, GraphNode).
    private static IEnumerable<FileSourceUse> EnumeratePropertyValueFileSources(
        object? value, TimeRange? localRange, bool skipDisabledElements, HashSet<EngineObject> visitedValues,
        ObjectWalkContext? walkContext = null)
    {
        if (value is IFileSource fileSource)
        {
            yield return new FileSourceUse(fileSource);
            yield break;
        }

        if (walkContext?.ConnectedNodeInputs != null && value is System.Collections.IList list)
        {
            foreach (EngineObject item in list.OfType<EngineObject>())
            {
                if (item is Drawable drawable)
                {
                    if (skipDisabledElements && !drawable.IsEnabled.Value
                        || !TryVisitGraphDrawable(drawable, localRange, walkContext)) continue;
                    foreach (FileSourceUse source in EnumerateObjectFileSources(
                        drawable, walkContext, skipDisabledElements, localRange))
                        yield return source;
                    continue;
                }
                foreach (FileSourceUse source in EnumeratePropertyValueFileSources(item, localRange, skipDisabledElements, visitedValues, walkContext))
                    yield return source;
            }
            yield break;
        }

        // A DrawableBrush paints an area with a nested Drawable that BrushConstructor renders when the
        // owning shape draws, and a DrawableTextureSource in a 3D material or skybox
        // renders its nested Drawable via GetTexture, opening that drawable's files. Either drawable is
        // reachable only as a property value, so route it through the guarded drawable walk. VisitedTargets
        // stops a structurally-reached drawable being walked twice.
        if (walkContext is not null
            && ResolveNestedDrawable(value, walkContext) is { } nestedDrawable
            && (!skipDisabledElements || nestedDrawable.IsEnabled.Value)
            && walkContext.VisitedTargets.Add(nestedDrawable))
        {
            foreach (FileSourceUse source in EnumerateObjectFileSources(
                nestedDrawable, walkContext, skipDisabledElements, localRange))
                yield return source;
            // Fall through so the brush's own remaining properties (Transform, …) are still walked.
        }

        // A SceneSound held as a property value (an audio visualizer's Source) contributes only its
        // referenced scene's audio; the structural `obj is SceneSound` walk never fires for a value.
        if (walkContext is { } soundContext && value is SceneSound sceneSound
            && ResolveExpressionValue<Scene>(sceneSound, sceneSound.ReferencedScene, walkContext: walkContext) is { } referencedScene)
        {
            // Shifted into referenced-scene time, like the embed composes it.
            TimeRange? soundWindow = IsIdentityAudioMap(sceneSound) ? localRange?.AddStart(referencedScene.Start.Value) : null;
            foreach (FileSourceUse source in EnumerateReferencedSceneSources(
                referencedScene, soundContext.VisitedScenes, skipDisabledElements, CompositionTarget.Audio, soundWindow, soundWindow,
                soundContext.FrameRate, soundContext.FrameGrid?.Shifted(referencedScene.Start.Value - sceneSound.Start)))
                yield return source;

            yield break;
        }

        // A SoundGroup held as a property value (AudioVisualizerDrawable.Source) is composed by the
        // graphics render, but the object walk's `obj is SoundGroup` branch never fires here (the
        // enumerated object is the visualizer, not the group), so recurse its child Sounds directly,
        // honouring the same IsEnabled gate the audio compose applies.
        if (value is SoundGroup soundGroup)
        {
            if (!visitedValues.Add(soundGroup))
                yield break;

            foreach (Sound child in soundGroup.Children)
            {
                if (skipDisabledElements && !child.IsEnabled.Value)
                    continue;

                foreach (FileSourceUse source in EnumeratePropertyValueFileSources(child, localRange, skipDisabledElements, visitedValues, walkContext))
                    yield return source;
            }

            yield break;
        }

        if (value is not EngineObject engineObject
            || value is Drawable or SceneSound or Scene or Element or GraphNode
            || (skipDisabledElements && !engineObject.IsEnabled.Value)
            || !visitedValues.Add(engineObject))
        {
            yield break;
        }

        foreach (FileSourceUse source in EnumeratePropertyFileSources(engineObject, localRange, skipDisabledElements, visitedValues, walkContext?.SceneWindow, walkContext))
            yield return source;
    }

    // The render uses the effective Drawable of a DrawableBrush / DrawableTextureSource, so resolve an
    // expression-supplied one.
    private static Drawable? ResolveNestedDrawable(object? value, ObjectWalkContext walkContext)
        => value switch
        {
            DrawableBrush brush => ResolveExpressionValue<Drawable>(brush, brush.Drawable, walkContext: walkContext),
            DrawableTextureSource textureSource
                => ResolveExpressionValue<Drawable>(textureSource, textureSource.Drawable, walkContext: walkContext),
            _ => null,
        };

    // A reference-expression resolves to another object's value (or one of its properties) by id; the
    // render opens whatever file source that yields. Resolve it as the render does, scene first, and route the
    // target through the value recursion. A cross-referenced target has its own guarded walk when it is
    // reached structurally, so recursing its resolved value here (guarded by visitedValues) only adds the
    // file sources it exposes as a value, without re-walking a scene/element/drawable navigator.
    private static IEnumerable<FileSourceUse> EnumerateExpressionFileSources(
        EngineObject owner, IExpression? expression, TimeRange? localRange, bool skipDisabledElements, HashSet<EngineObject> visitedValues,
        TimeRange? sceneWindow = null, HashSet<IProperty>? visitedExpressionProps = null, ObjectWalkContext? walkContext = null)
    {
        if (expression is not IReferenceExpression reference)
            yield break;

        if (FindStandIn(reference, walkContext, out EngineObject? standInOwner) is { } standIn)
        {
            // It is read outside the scene, at the time there.
            TimeRange? outerWindow = sceneWindow?.AddStart(walkContext!.Placed!.TimeOffset);
            foreach (FileSourceUse source in EnumerateReferencedPropertySources(
                         standInOwner!, standIn, localRange is null ? null : outerWindow?.SubtractStart(standInOwner!.Start), skipDisabledElements,
                         visitedValues, outerWindow, visitedExpressionProps, LeavePlacement(walkContext, outerWindow)))
                yield return source;

            yield break;
        }

        if (ReferenceScope.Find(owner, reference.ObjectId) is not EngineObject target)
            yield break;

        // The keyframes of the target count from its own start, those of a scene input from the scene's.
        if (localRange is not null)
            localRange = sceneWindow?.SubtractStart(target.Start);

        if (!reference.HasPropertyPath)
        {
            foreach (FileSourceUse source in EnumeratePropertyValueFileSources(target, localRange, skipDisabledElements, visitedValues, walkContext))
                yield return source;

            yield break;
        }

        // "GUID.PropertyName" resolves through PropertyLookup.TryGetPropertyValue, which looks up the
        // target's IProperty surface. Mirror that resolution and enumerate the same way the property walk
        // does (its own expression, animated keyframes, and current value) so the reference reaches sources
        // hidden in the target's animation/expression, not just its current value.
        IProperty? property = target.Properties.FirstOrDefault(
            p => string.Equals(p.Name, reference.PropertyPath, StringComparison.OrdinalIgnoreCase));
        if (property is null)
            yield break;

        foreach (FileSourceUse source in EnumerateReferencedPropertySources(
                     target, property, localRange, skipDisabledElements, visitedValues, sceneWindow, visitedExpressionProps, walkContext))
            yield return source;
    }

    private static IEnumerable<FileSourceUse> EnumerateReferencedPropertySources(
        EngineObject target, IProperty property, TimeRange? localRange, bool skipDisabledElements, HashSet<EngineObject> visitedValues,
        TimeRange? sceneWindow, HashSet<IProperty>? visitedExpressionProps, ObjectWalkContext? walkContext)
    {
        if (walkContext?.ConnectedNodeInputs?.Contains(property) == true) yield break;
        // A cyclic reference chain (Target.Expression -> Target) would recurse forever; the render's
        // IsEvaluating guard breaks the cycle to DefaultValue, contributing no sources, so stop
        // descending on a re-visited property.
        visitedExpressionProps ??= new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        if (!visitedExpressionProps.Add(property))
            yield break;

        foreach (FileSourceUse source in EnumerateExpressionFileSources(target, (property as IExpressionProperty)?.Expression, localRange, skipDisabledElements, visitedValues, sceneWindow, visitedExpressionProps, walkContext))
            yield return source;

        bool targetExpressionOverrides = localRange is not null && HasActiveExpression(property, walkContext);
        bool targetBaseOverridden = localRange is not null && (targetExpressionOverrides || AnimationSuppliesValue(property.GetKeyFrameAnimation()));
        if (!targetBaseOverridden)
        {
            foreach (FileSourceUse source in EnumeratePropertyValueFileSources(property.Value, localRange, skipDisabledElements, visitedValues, walkContext))
                yield return source;
        }

        if (!targetExpressionOverrides)
        {
            // The target property renders through PropertyLookup at scene time, so a global-clock
            // source animation on it is windowed by sceneWindow just like a direct property.
            foreach (FileSourceUse source in EnumerateAnimatedFileSources(property.GetKeyFrameAnimation(), localRange, skipDisabledElements, visitedValues, sceneWindow, walkContext))
                yield return source;
        }
    }

    // The property that a placement has in place of the one that reference names, or null.
    private static IProperty? FindStandIn(IReferenceExpression reference, ObjectWalkContext? walkContext, out EngineObject? owner)
    {
        IProperty? standIn = reference.HasPropertyPath ? walkContext?.Placed?.FindStandIn(reference.ObjectId, reference.PropertyPath) : null;
        owner = standIn?.GetOwnerObject() as EngineObject;
        return owner is null ? null : standIn;
    }

    private static ObjectWalkContext LeavePlacement(ObjectWalkContext walkContext, TimeRange? outerWindow)
        => walkContext with { Placed = walkContext.Placed?.Outer, SceneWindow = outerWindow, FrameGrid = null };

    // The base value goes unused only when every keyframe is non-null. When in doubt it is counted, so a
    // file the render falls back to is never omitted.
    private static bool AnimationSuppliesValue(IKeyFrameAnimation? animation)
        => animation is { KeyFrames.Count: > 0 }
           && animation.KeyFrames.All(k => k.Value is not null);

    // An expression replaces the base value, so resolve a reference expression as the evaluator does (an
    // unresolvable one yields DefaultValue); only an expression this walk cannot evaluate uses Value.
    private static T? ResolveExpressionValue<T>(EngineObject owner, IProperty property, HashSet<IProperty>? visited = null,
        ObjectWalkContext? walkContext = null)
        where T : class
    {
        if (walkContext?.ConnectedNodeInputs?.Contains(property) == true) return null;
        // A user-constructed reference chain (Target.Expression -> Target) can cycle; the engine's own
        // evaluation is cycle-guarded by ExpressionContext, breaking the cycle to DefaultValue (null for
        // a reference type). This reference walk is outside that guard, so track visited properties and
        // return DefaultValue on re-entry — never Value, which the render never opens.
        visited ??= new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        if (!visited.Add(property))
            return property.DefaultValue as T;

        if (property is IExpressionProperty { Expression: IReferenceExpression reference })
        {
            if (FindStandIn(reference, walkContext, out EngineObject? standInOwner) is { } standIn)
                return ResolveExpressionValue<T>(standInOwner!, standIn, visited, LeavePlacement(walkContext!, null));

            if (ReferenceScope.Find(owner, reference.ObjectId) is { } resolved)
            {
                if (!reference.HasPropertyPath)
                    return resolved as T ?? property.DefaultValue as T;

                if (resolved is EngineObject target)
                {
                    if (target.Properties.FirstOrDefault(
                            p => string.Equals(p.Name, reference.PropertyPath, StringComparison.OrdinalIgnoreCase)) is { } targetProperty)
                    {
                        return ResolveExpressionValue<T>(target, targetProperty, visited, walkContext);
                    }
                }
            }

            // Reference present but unresolvable (missing id/path, or a non-EngineObject on the path):
            // the evaluator returns DefaultValue, so a stale Value must not leak into preflight.
            return property.DefaultValue as T;
        }

        return property.Value as T;
    }

    private static IEnumerable<FileSourceUse> EnumerateAnimatedFileSources(
        IKeyFrameAnimation? animation, TimeRange? localRange = null, bool skipDisabledElements = false, HashSet<EngineObject>? visitedValues = null,
        TimeRange? sceneWindow = null, ObjectWalkContext? walkContext = null)
    {
        if (animation is not { } keyFrameAnimation)
            yield break;

        visitedValues ??= new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);

        // Global-clock keyframes are sampled at scene time, element-local keyframes at localRange. Pick
        // the matching window; a null sceneWindow (descent crossed a time remap, so scene time is no
        // longer known) falls back to the broad walk for global-clock keyframes.
        TimeRange? window = keyFrameAnimation.UseGlobalClock.Value ? sceneWindow : localRange;

        IReadOnlyList<IKeyFrame> keyFrames = keyFrameAnimation.KeyFrames;
        for (int i = 0; i < keyFrames.Count; i++)
        {
            // A keyframe value is either a direct IFileSource or an EngineObject holding nested sources
            // (an animated Fill switching to an ImageBrush, an animated LutEffect, …); a null value
            // contributes nothing (the render falls back to the base, handled by AnimationSuppliesValue).
            if (keyFrames[i].Value is not { } value)
                continue;

            // Keyframe i is the sampled value on (previous key time, this key time]. A zero-length window is
            // checked as a point.
            if (window is { } range)
            {
                MediaTime spanStart = i > 0 ? keyFrames[i - 1].KeyTime.Value : MediaTime.MinValue;
                MediaTime spanEnd = i < keyFrames.Count - 1 ? keyFrames[i].KeyTime.Value : MediaTime.MaxValue;
                bool keep = range.Duration <= MediaTime.Zero
                    ? spanStart < range.Start && range.Start <= spanEnd
                    : spanStart < range.End && range.Start <= spanEnd;
                if (!keep)
                    continue;
            }

            foreach (FileSourceUse source in EnumeratePropertyValueFileSources(value, localRange, skipDisabledElements, visitedValues, walkContext))
                yield return source;
        }
    }
}
