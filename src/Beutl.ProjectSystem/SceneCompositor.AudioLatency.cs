using System.Collections;
using System.Collections.Specialized;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl;

public sealed partial class SceneCompositor
{
    private enum EffectLatencyClass
    {
        // Guaranteed 0 fixed latency regardless of source sample rate.
        ZeroFixed,

        // Guaranteed non-fixed latency (HasFixedLatency == false) regardless of source sample rate.
        NonFixed,

        // May produce a positive fixed latency (or depends on an expression / custom effect).
        PositiveOrUnknownFixed,
    }

    private bool ShouldInvalidateAudio(object? sender, EventArgs e)
    {
        // Scene.Children_CollectionChanged raises Scene.Edited(Scene, ElementEditedEventArgs);
        // OnChildrenCollectionChanged handles audio invalidation using the exact added/removed elements.
        if (ReferenceEquals(sender, Scene) && e is ElementEditedEventArgs)
            return false;

        // If any audio object has a dynamic expression (which could reference a Drawable, Element or layer property),
        // conservatively treat scene edits as audio-affecting.
        AudioEligibilitySnapshot? eligibility = _audioEligibility;
        if (eligibility?.HasAudioExpressions == true)
            return true;

        // Scene.OnLayerFlagChanged / OnLayerZIndexChanged raise Scene.Edited(layer, EventArgs.Empty);
        // ObserveLayer handles ZIndex, IsSolo, and IsAudioMuted directly, leaving IsVideoMuted graphics-only.
        if (sender is TimelineLayer)
            return false;

        if (sender is Element element)
            return ElementAffectsAudio(element, eligibility);

        IHierarchical? current = sender switch
        {
            IProperty property => property.GetOwnerObject() as IHierarchical,
            IHierarchical hierarchical => hierarchical,
            _ => null,
        };

        if (current is null)
            return true;

        // Walk up the hierarchy. An edit originating strictly inside a Graphics-only top-level object of an
        // Element (Drawable, Object3D, Light3D, ClipTransition, or any nested Brush/Transform/FilterEffect/KeyFrame)
        // cannot affect audio composition.
        IHierarchical? child = null;
        while (current is not null)
        {
            if (current is Element)
            {
                return child is not EngineObject topObject
                    || topObject.GetCompositionTarget() != CompositionTarget.Graphics;
            }

            if (current is SceneInput or ProjectSystem.Scene)
                return true;

            child = current;
            current = current.HierarchicalParent;
        }

        // Detached or unknown hierarchy: fail safe and invalidate audio.
        return true;
    }

    private bool CollectionChangeAffectsAudio(NotifyCollectionChangedEventArgs e)
    {
        AudioEligibilitySnapshot? eligibility = _audioEligibility;
        if (eligibility is null || eligibility.HasAudioExpressions)
            return true;

        if (e.Action is NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Move)
            return true;

        return AnyElementAffectsAudio(e.NewItems, eligibility) || AnyElementAffectsAudio(e.OldItems, eligibility);
    }

    private static bool AnyElementAffectsAudio(IList? items, AudioEligibilitySnapshot eligibility)
    {
        if (items is null)
            return false;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is Element element && ElementAffectsAudio(element, eligibility))
                return true;
        }

        return false;
    }

    private static bool ElementAffectsAudio(Element element, AudioEligibilitySnapshot? eligibility)
    {
        // If eligibility has not been built yet, or this element previously contributed audio/unknown objects
        // (for example, the last Sound was just removed from element.Objects), invalidate audio.
        if (eligibility is null || eligibility.ByElement.ContainsKey(element))
            return true;

        return HasNonGraphicsObject(element);
    }

    private static bool HasNonGraphicsObject(Element element)
    {
        foreach (EngineObject obj in element.Objects)
        {
            if (obj.GetCompositionTarget() != CompositionTarget.Graphics)
                return true;
        }

        return false;
    }

    private static bool LayerCollectionChangeAffectsAudio(NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Move
            or NotifyCollectionChangedAction.Replace)
        {
            return true;
        }

        return AnyAudioLayerFlag(e.NewItems) || AnyAudioLayerFlag(e.OldItems);
    }

    private static bool AnyAudioLayerFlag(IList? items)
    {
        if (items is null)
            return false;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is TimelineLayer layer && (layer.IsAudioMuted.Value || layer.IsSolo.Value))
                return true;
        }

        return false;
    }

    private static bool HasDynamicExpression(EngineObject obj)
    {
        IReadOnlyList<IProperty> properties = obj.RegisteredProperties;
        for (int i = 0; i < properties.Count; i++)
        {
            IProperty property = properties[i];
            if (property is IExpressionProperty exprProp)
            {
                if (exprProp.HasExpression)
                {
                    // A direct ReferenceExpression<Scene?> (no property path) only resolves a Scene by ID
                    // from the project, so editing a graphics object in this scene cannot affect it.
                    if (!(property.ValueType == typeof(Scene)
                        && exprProp.Expression is IReferenceExpression { HasPropertyPath: false }))
                    {
                        return true;
                    }
                }
                else if (exprProp.Expression is IComponentAnimation componentAnimation)
                {
                    IReadOnlyList<IProperty> components = componentAnimation.Components;
                    for (int k = 0; k < components.Count; k++)
                    {
                        if (components[k] is IExpressionProperty { HasExpression: true })
                            return true;
                    }
                }
            }

            if (property is IListProperty listProp)
            {
                if (typeof(EngineObject).IsAssignableFrom(listProp.ElementType))
                {
                    int count = listProp.Count;
                    for (int j = 0; j < count; j++)
                    {
                        if (listProp[j] is EngineObject item
                            && ReferenceEquals(item.HierarchicalParent, obj)
                            && HasDynamicExpression(item))
                        {
                            return true;
                        }
                    }
                }
            }
            else if (typeof(EngineObject).IsAssignableFrom(property.ValueType)
                && !typeof(MediaSource).IsAssignableFrom(property.ValueType)
                && property.Value is EngineObject child
                && ReferenceEquals(child.HierarchicalParent, obj)
                && HasDynamicExpression(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanHavePotentialFixedLatency(EngineObject obj)
    {
        switch (obj)
        {
            case PortalObject:
            case FallbackSound:
            case SceneSound:
                // PortalObject only routes other elements already scanned in Scene.Children;
                // FallbackSound emits no outputs; SceneSound's SceneNode always has HasFixedLatency == false.
                return false;

            case SourceSound sourceSound:
                if (!sourceSound.IsEnabled.Value)
                    return false;
                if (!sourceSound.Source.HasExpression && sourceSound.Source.Value is null)
                    return false;
                return sourceSound.Effect.HasExpression
                    || ClassifyEffectChain(sourceSound.Effect.Value) == EffectLatencyClass.PositiveOrUnknownFixed;

            case SoundGroup soundGroup:
                if (!soundGroup.IsEnabled.Value)
                    return false;
                if (soundGroup.Effect.HasExpression
                    || ClassifyEffectChain(soundGroup.Effect.Value) == EffectLatencyClass.PositiveOrUnknownFixed)
                {
                    return true;
                }

                for (int i = 0; i < soundGroup.Children.Count; i++)
                {
                    if (CanHavePotentialFixedLatency(soundGroup.Children[i]))
                        return true;
                }

                return false;

            case Sound customSound:
                return customSound.IsEnabled.Value;

            default:
                // Non-Sound EngineObjects never produce Sound.Resource outputs for Composer.
                return false;
        }
    }

    private static EffectLatencyClass ClassifyEffectChain(AudioEffect? effect)
    {
        EffectLatencyClass state = EffectLatencyClass.ZeroFixed;
        ClassifyEffectNode(effect, ref state);
        return state;
    }

    private static void ClassifyEffectNode(AudioEffect? effect, ref EffectLatencyClass state)
    {
        if (effect is null || !effect.IsEnabled.Value)
            return;

        switch (effect)
        {
            case AudioEffectGroup group:
                for (int i = 0; i < group.Children.Count; i++)
                {
                    ClassifyEffectNode(group.Children[i], ref state);
                }
                return;

            case FallbackAudioEffect:
            case CompressorEffect:
            case DelayEffect:
            case DuckingEffect:
            case EqualizerEffect:
            case FadeEffect:
            case GateEffect:
            case NoiseReductionEffect:
            case PitchShiftEffect:
            case ResamplingEffect:
            case RingModulatorEffect:
            case TimeStretchEffect:
                // Zero-latency pass-throughs (TimeStretchNode preserves ZeroFixed when upstream is 0,
                // preserves NonFixed when upstream is NonFixed, and stays PositiveOrUnknownFixed otherwise).
                return;

            case LimiterEffect limiter:
                if (AnimationSampler.IsAnimated(limiter.Lookahead))
                {
                    state = EffectLatencyClass.NonFixed;
                }
                else if (float.IsFinite(limiter.Lookahead.Value) && limiter.Lookahead.Value > 0f
                    && state == EffectLatencyClass.ZeroFixed)
                {
                    state = EffectLatencyClass.PositiveOrUnknownFixed;
                }
                return;

            case VibratoEffect vibrato:
                if (AnimationSampler.IsAnimated(vibrato.Depth)
                    || (float.IsFinite(vibrato.Depth.Value) && vibrato.Depth.Value > 0f))
                {
                    state = EffectLatencyClass.NonFixed;
                }
                return;

            default:
                // External or test AudioEffect: conservatively assume it can introduce or transform fixed latency.
                state = EffectLatencyClass.PositiveOrUnknownFixed;
                return;
        }
    }

    private static bool TryComputeBuiltInFixedLatency(
        AudioEffect? effect,
        int sourceSampleRate,
        int outputSampleRate,
        out int? fixedLatency)
    {
        int chainRate = sourceSampleRate;
        int latency = 0;
        bool isFixed = true;
        if (!TryAccumulateBuiltInEffectLatency(effect, outputSampleRate, ref chainRate, ref latency, ref isFixed))
        {
            fixedLatency = null;
            return false;
        }

        if (!isFixed || latency == int.MaxValue)
        {
            fixedLatency = null;
            return true;
        }

        if (chainRate != outputSampleRate)
            latency = AudioLatency.ScaleSampleCount(latency, chainRate, outputSampleRate);

        fixedLatency = latency == int.MaxValue ? null : latency;
        return true;
    }

    private static bool TryAccumulateBuiltInEffectLatency(
        AudioEffect? effect,
        int outputSampleRate,
        ref int chainRate,
        ref int latency,
        ref bool isFixed)
    {
        if (effect is null || !effect.IsEnabled.Value)
            return true;

        switch (effect)
        {
            case AudioEffectGroup group:
                for (int i = 0; i < group.Children.Count; i++)
                {
                    if (!TryAccumulateBuiltInEffectLatency(
                            group.Children[i], outputSampleRate, ref chainRate, ref latency, ref isFixed))
                    {
                        return false;
                    }
                }
                return true;

            case FallbackAudioEffect:
            case CompressorEffect:
            case DelayEffect:
            case EqualizerEffect:
            case FadeEffect:
            case GateEffect:
            case NoiseReductionEffect:
            case PitchShiftEffect:
            case RingModulatorEffect:
                return true;

            case DuckingEffect ducking:
                // CreateSoundEffectChain may insert a ResampleNode before the first DuckingNode when
                // chainRate != outputSampleRate; fall back to full graph evaluation in that rare case.
                if (chainRate != outputSampleRate && ducking.SourceLayers.Count > 0)
                    return false;
                return true;

            case ResamplingEffect:
                if (chainRate != outputSampleRate)
                {
                    if (isFixed)
                        latency = AudioLatency.ScaleSampleCount(latency, chainRate, outputSampleRate);
                    chainRate = outputSampleRate;
                }
                return true;

            case LimiterEffect limiter:
                if (AnimationSampler.IsAnimated(limiter.Lookahead))
                {
                    isFixed = false;
                }
                else if (isFixed)
                {
                    int own = LimiterParameters.ToLatencySamples(limiter.Lookahead.Value, chainRate);
                    latency = AudioLatency.SaturatingAdd(latency, own);
                }
                return true;

            case VibratoEffect vibrato:
                if (VibratoEffect.GetHeldSamples(vibrato.Depth, chainRate) != 0)
                    isFixed = false;
                return true;

            case TimeStretchEffect:
                // When upstream latency is 0 (or already non-fixed), TimeStretchNode leaves it unchanged.
                // When upstream has positive fixed latency, fall back to the actual TimeStretchNode mapping.
                return !isFixed || latency == 0;

            default:
                return false;
        }
    }

    // Computes the exact playback alignment latency over scanRange without eagerly opening MediaReaders or
    // building DSP graphs for distant zero-latency clips.
    internal int ComputePlaybackLatency(
        Composer composer,
        TimeRange scanRange,
        TimeRange? immediateRange,
        bool forEmbeddedScene)
    {
        AudioEligibilitySnapshot eligibility = GetAudioEligibility();
        if (!eligibility.HasPotentialFixedLatency)
            return 0;

        using var currentElements = new PooledList<Element>();
        SortLayers(scanRange, currentElements, CompositionTarget.Audio);
        if (currentElements.Count == 0)
            return 0;

        int minimum = int.MaxValue;
        int maximum = 0;

        // Partition elements into portal-involved (elements with enabled portals plus their transitive layer spans)
        // and independent elements.
        bool[]? isPortalInvolved = MarkPortalInvolvedElements(currentElements);
        bool evaluatePortals = false;
        if (isPortalInvolved is not null)
        {
            for (int i = 0; i < currentElements.Count; i++)
            {
                if (isPortalInvolved[i] && ElementHasPotentialFixedLatency(currentElements[i]))
                {
                    evaluatePortals = true;
                    break;
                }
            }
        }

        using var tmpObjects = new PooledList<EngineObject>();
        using var flow = new PooledList<EngineObject.Resource>();
        CompositorContext? singleContext = null;
        Dictionary<Uri, int>? knownUriSampleRates = null;
        List<(Element Element, Sound Sound)>? deferredNonFixedEmbedded = null;
        List<(Element Element, Sound Sound)>? deferredZeroEmbedded = null;
        bool deferredPortalsForEmbedded = isPortalInvolved is not null && !evaluatePortals && forEmbeddedScene;

        CompositorContext GetSingleContext()
            => singleContext ??= new CompositorContext(scanRange.Start, this, flow, [], CompositionTarget.Audio);

        bool RecordSoundLatencies(Sound.Resource resource)
        {
            foreach (int? latency in composer.GetFixedLatencies(resource))
            {
                if (latency is { } fixedLatency)
                {
                    minimum = Math.Min(minimum, fixedLatency);
                    maximum = Math.Max(maximum, fixedLatency);
                }
                else if (forEmbeddedScene)
                {
                    return false;
                }
            }
            return true;
        }

        // elementFlow is the list that context collects into. It is left empty for the next element.
        bool RecordElementLatencies(
            Element element, CompositorContext context, PooledList<EngineObject.Resource> elementFlow)
        {
            CollectResourcesFromElement(element, context, tmpObjects);
            bool alignable = true;
            foreach (EngineObject.Resource resource in elementFlow.Span)
            {
                if (resource is Sound.Resource soundRes && !RecordSoundLatencies(soundRes))
                {
                    alignable = false;
                    break;
                }
            }

            elementFlow.Clear();
            return alignable;
        }

        bool EvaluatePortalSubset()
        {
            using var portalElements = new PooledList<Element>();
            for (int i = 0; i < currentElements.Count; i++)
            {
                if (isPortalInvolved![i])
                    portalElements.Add(currentElements[i]);
            }

            using var portalFlow = new PooledList<EngineObject.Resource>();
            var portalCtx = new CompositorContext(
                scanRange.Start, this, portalFlow, portalElements, CompositionTarget.Audio);
            for (int i = 0; i < portalElements.Count; i++)
            {
                if (!RecordElementLatencies(portalElements[i], portalCtx, portalFlow))
                    return false;
            }

            return true;
        }

        if (evaluatePortals && !EvaluatePortalSubset())
            return 0;

        // Inspect elements intersecting the immediate playback block first so their cached
        // SoundSource.Resource populates knownUriSampleRates before distant clips sharing the same URI.
        int passCount = immediateRange.HasValue ? 2 : 1;
        for (int pass = 0; pass < passCount; pass++)
        {
            for (int i = 0; i < currentElements.Count; i++)
            {
                if (isPortalInvolved is not null && isPortalInvolved[i])
                    continue;

                Element element = currentElements[i];
                if (immediateRange is { } imm)
                {
                    bool isImmediate = element.Range.Intersects(imm);
                    if ((pass == 0) != isImmediate)
                        continue;
                }

                tmpObjects.Clear();
                element.CollectObjects(CompositionTarget.Audio, tmpObjects);
                if (HasOperatorAfterInput(tmpObjects.Span))
                {
                    if ((forEmbeddedScene || ElementHasPotentialFixedLatency(element))
                        && !RecordElementLatencies(element, GetSingleContext(), flow))
                    {
                        return 0;
                    }
                    continue;
                }

                foreach (EngineObject obj in tmpObjects.Span)
                {
                    if (obj is not Sound sound || !sound.IsEnabled.Value)
                        continue;

                    switch (sound)
                    {
                        case FallbackSound:
                            continue;

                        case SceneSound sceneSound:
                            if (!forEmbeddedScene)
                                continue;
                            if (!sceneSound.ReferencedScene.HasExpression)
                            {
                                if (sceneSound.ReferencedScene.Value is not null)
                                    return 0;
                                continue;
                            }
                            (deferredNonFixedEmbedded ??= []).Add((element, sceneSound));
                            continue;

                        case SourceSound sourceSound:
                            if (!sourceSound.Source.HasExpression && sourceSound.Source.Value is null)
                                continue;

                            EffectLatencyClass effectClass = sourceSound.Effect.HasExpression
                                ? EffectLatencyClass.PositiveOrUnknownFixed
                                : ClassifyEffectChain(sourceSound.Effect.Value);

                            if (effectClass == EffectLatencyClass.ZeroFixed)
                            {
                                if (forEmbeddedScene)
                                    (deferredZeroEmbedded ??= []).Add((element, sourceSound));
                                continue;
                            }

                            if (effectClass == EffectLatencyClass.NonFixed)
                            {
                                if (forEmbeddedScene)
                                    (deferredNonFixedEmbedded ??= []).Add((element, sourceSound));
                                continue;
                            }

                            if (!sourceSound.Source.HasExpression
                                && !sourceSound.Effect.HasExpression
                                && sourceSound.Source.Value is { HasUri: true } soundSource)
                            {
                                knownUriSampleRates ??= [];
                                int srcRate = ResolveSourceSampleRate(
                                    sourceSound,
                                    soundSource,
                                    element,
                                    immediateRange,
                                    GetSingleContext(),
                                    knownUriSampleRates);
                                if (srcRate <= 0)
                                    continue;

                                if (TryComputeBuiltInFixedLatency(
                                        sourceSound.Effect.Value, srcRate, composer.SampleRate, out int? fixedLat))
                                {
                                    if (fixedLat is { } fixedLatency)
                                    {
                                        minimum = Math.Min(minimum, fixedLatency);
                                        maximum = Math.Max(maximum, fixedLatency);
                                    }
                                    else if (forEmbeddedScene)
                                    {
                                        return 0;
                                    }
                                    continue;
                                }
                            }

                            if (GetOrCreateResource(sourceSound, GetSingleContext()) is Sound.Resource evaluatedSource
                                && !RecordSoundLatencies(evaluatedSource))
                            {
                                return 0;
                            }
                            continue;

                        case SoundGroup soundGroup:
                            if (!CanHavePotentialFixedLatency(soundGroup))
                            {
                                // Its effect or a child can still have a latency that is not fixed.
                                if (forEmbeddedScene)
                                    (deferredNonFixedEmbedded ??= []).Add((element, soundGroup));
                                continue;
                            }

                            if (GetOrCreateResource(soundGroup, GetSingleContext()) is Sound.Resource evaluatedGroup
                                && !RecordSoundLatencies(evaluatedGroup))
                            {
                                return 0;
                            }
                            continue;

                        default:
                            if (GetOrCreateResource(sound, GetSingleContext()) is Sound.Resource evaluatedCustom
                                && !RecordSoundLatencies(evaluatedCustom))
                            {
                                return 0;
                            }
                            continue;
                    }
                }
            }
        }

        if (!forEmbeddedScene)
            return maximum;

        if (maximum == 0)
            return 0;

        // Embedded scene with positive fixed latency found: first verify no deferred non-fixed output
        // forces the embed back to 0.
        if (deferredNonFixedEmbedded is not null)
        {
            foreach ((Element element, Sound sound) in deferredNonFixedEmbedded)
            {
                if (sound is SourceSound { Source: { HasExpression: false, Value: { HasUri: true } src } } srcSound)
                {
                    knownUriSampleRates ??= [];
                    int srcRate = ResolveSourceSampleRate(
                        srcSound, src, element, immediateRange, GetSingleContext(), knownUriSampleRates);
                    if (srcRate > 0)
                        return 0;
                    continue;
                }

                if (GetOrCreateResource(sound, GetSingleContext()) is Sound.Resource res
                    && !RecordSoundLatencies(res))
                {
                    return 0;
                }
            }
        }

        // Next check if any deferred portal group produces a non-fixed or lower-latency output.
        if (deferredPortalsForEmbedded && !EvaluatePortalSubset())
            return 0;

        // Finally, if all seen fixed outputs share the same latency (minimum >= maximum), check deferred
        // zero-latency outputs until the first readable one drops minimum to 0.
        if (minimum >= maximum && deferredZeroEmbedded is not null)
        {
            foreach ((Element element, Sound sound) in deferredZeroEmbedded)
            {
                if (sound is SourceSound { Source: { HasExpression: false, Value: { HasUri: true } src } } srcSound)
                {
                    knownUriSampleRates ??= [];
                    int srcRate = ResolveSourceSampleRate(
                        srcSound, src, element, immediateRange, GetSingleContext(), knownUriSampleRates);
                    if (srcRate > 0)
                    {
                        minimum = 0;
                        break;
                    }
                    continue;
                }

                if (GetOrCreateResource(sound, GetSingleContext()) is Sound.Resource res)
                {
                    if (!RecordSoundLatencies(res))
                        return 0;
                    if (minimum < maximum)
                        break;
                }
            }
        }

        return minimum >= maximum ? 0 : maximum;
    }

    private int ResolveSourceSampleRate(
        SourceSound sourceSound,
        SoundSource soundSource,
        Element element,
        TimeRange? immediateRange,
        CompositorContext context,
        Dictionary<Uri, int> knownUriSampleRates)
    {
        Uri uri = soundSource.Uri;
        if (knownUriSampleRates.TryGetValue(uri, out int cachedRate))
            return cachedRate;

        // If this SourceSound is already cached or intersects the immediate playback block,
        // reuse/populate the compositor's cache directly rather than opening the file twice.
        if (_resourceCache.TryGetValue(sourceSound, out _)
            || (immediateRange is { } immediate && element.Range.Intersects(immediate)))
        {
            var res = (SourceSound.Resource)GetOrCreateResource(sourceSound, context);
            int rate = res.Source?.SampleRate ?? 0;
            knownUriSampleRates[uri] = rate;
            return rate;
        }

        // Distant clip: probe sample rate with a temporary resource so we do not retain an open
        // MediaReader handle for a clip minutes away.
        using SoundSource.Resource probe = soundSource.ToResource(context);
        int probedRate = probe.SampleRate;
        knownUriSampleRates[uri] = probedRate;
        return probedRate;
    }

    private static bool[]? MarkPortalInvolvedElements(PooledList<Element> currentElements)
    {
        bool[]? marked = null;
        bool expanded;
        do
        {
            expanded = false;
            for (int i = 0; i < currentElements.Count; i++)
            {
                Element element = currentElements[i];
                if (!HasPortal(element))
                    continue;

                marked ??= new bool[currentElements.Count];
                if (!marked[i])
                {
                    marked[i] = true;
                    expanded = true;
                }

                foreach (EngineObject obj in element.Objects)
                {
                    if (obj is not PortalObject { IsEnabled.Value: true } portal)
                        continue;

                    if (portal.Count.HasExpression)
                    {
                        int first = portal.ZIndex.Value + 1;
                        for (int j = 0; j < currentElements.Count; j++)
                        {
                            if (!marked[j] && currentElements[j].ZIndex.Value >= first)
                            {
                                marked[j] = true;
                                expanded = true;
                            }
                        }
                    }
                    else
                    {
                        (int first, int last) = portal.GetInputLayerSpan(portal.Count.Value);
                        for (int j = 0; j < currentElements.Count; j++)
                        {
                            int z = currentElements[j].ZIndex.Value;
                            if (!marked[j] && z >= first && z <= last)
                            {
                                marked[j] = true;
                                expanded = true;
                            }
                        }
                    }
                }
            }
        } while (expanded);

        return marked;
    }

    // An operator such as SoundGroup takes in the sounds before it in the element, so their latencies add up and the
    // objects cannot be read one by one.
    private static bool HasOperatorAfterInput(ReadOnlySpan<EngineObject> objects)
    {
        for (int i = 1; i < objects.Length; i++)
        {
            if (objects[i] is IFlowOperator)
                return true;
        }

        return false;
    }

    private static bool ElementHasPotentialFixedLatency(Element element)
    {
        foreach (EngineObject obj in element.Objects)
        {
            if (obj.IsEnabled.Value
                && obj.GetCompositionTarget() != CompositionTarget.Graphics
                && CanHavePotentialFixedLatency(obj))
            {
                return true;
            }
        }

        return false;
    }
}
