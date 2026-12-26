using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private void ExecuteTargetCommand(RenderFragmentReference fragment, ImmediateCanvas destination)
        {
            var payload = (TargetCommandRenderFragmentPayload)fragment.Payload!;
            TargetCommandDescription description = payload.Description;
            var values = new EffectRenderValues();
            var inputReadbacks = new List<bool>();
            var inputRanges = new List<RenderExecutionInputRange>(fragment.Inputs.Length);
            for (int inputIndex = 0; inputIndex < fragment.Inputs.Length; inputIndex++)
            {
                IReadOnlyList<MaterializedRenderValue> inputValues = Materialize(
                    fragment.Inputs[inputIndex],
                    destination
                );
                RenderInputReadback readback = payload.InputReadbacks[inputIndex];
                readback.ValidateRuntimeCount(fragment.Inputs[inputIndex].ValueCardinality, inputValues.Count);
                inputRanges.Add(new RenderExecutionInputRange(values.Count, inputValues.Count));
                values.Append(inputValues);
                for (int valueIndex = 0; valueIndex < inputValues.Count; valueIndex++)
                    inputReadbacks.Add(readback.RequiresValue(valueIndex));
            }

            var images = new List<SurfaceSnapshot.Lease>(values.Count);
            Bitmap? targetSnapshot = null;
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            try
            {
                token.RunAndComplete(() =>
                {
                    List<RenderExecutionInput> inputs = CreateTargetCommandExecutionInputs(
                        token,
                        values,
                        inputReadbacks,
                        images
                    );
                    Rect affectedBounds = ResolveTargetRegion(description.AffectedRegion, fragment, destination);
                    Rect requiredRegion = ResolveTargetAccessRequirement(fragment, affectedBounds);
                    if (
                        description.Access == TargetAccess.Readback
                        && (requiredRegion.Width == 0 || requiredRegion.Height == 0)
                    )
                    {
                        // A readback-only root has no pixel-writing output requirement, but its
                        // authored callback still consumes the immutable preceding target token.
                        requiredRegion = affectedBounds;
                    }
                    CallbackCanvasCapability capability = description.AffectedRegion.Kind switch
                    {
                        TargetRegionKind.Empty => CallbackCanvasCapability.TargetCommandEmpty,
                        TargetRegionKind.Region => CallbackCanvasCapability.TargetCommandRegion,
                        TargetRegionKind.Full => CallbackCanvasCapability.TargetCommandFull,
                        _ => throw new InvalidOperationException("The target-command region is uninitialized."),
                    };
                    RenderCallbackCanvas callbackCanvas = RenderCallbackCanvas.CreateTargetAttached(
                        token,
                        requiredRegion,
                        destination,
                        capability
                    );
                    var session = new TargetCommandSession(
                        inputs,
                        inputRanges,
                        affectedBounds,
                        _options.Intent,
                        _options.Purpose,
                        callbackCanvas,
                        description.Resources,
                        description.Access == TargetAccess.Readback
                            ? () => TakeTargetSnapshot(ref targetSnapshot)
                            : null,
                        (program, policy) =>
                            ExecuteTargetFilterEffects(
                                fragment,
                                program,
                                policy,
                                values,
                                inputRanges,
                                destination,
                                requiredRegion
                            )
                    );
                    if (description.Access == TargetAccess.Readback)
                    {
                        RecordSynchronization();
                        targetSnapshot = SnapshotTarget(destination, requiredRegion);
                    }
                    description.Execute(session);
                    session.ValidateCompletion();
                });
            }
            finally
            {
                targetSnapshot?.Dispose();
                foreach (SurfaceSnapshot.Lease snapshot in images)
                    snapshot.Dispose();
                foreach (RenderFragmentReference input in fragment.Inputs)
                    CompleteFragmentUse(input);
            }
        }

        private void ExecuteRawTargetCommand(RenderFragmentReference fragment, ImmediateCanvas destination)
        {
            RawTargetCommandDescription description = (
                (RawTargetCommandRenderFragmentPayload)fragment.Payload!
            ).Description;
            using ImmediateCanvas view = destination.CreateExecutionView();
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            token.RunAndComplete(() =>
            {
                token.UseRawCanvas(view, canvas =>
                {
                    description.Execute(
                        new RawTargetCommandSession(
                            token,
                            canvas,
                            _options.Intent,
                            _options.Purpose,
                            description.Resources
                        )
                    );
                });
            });
        }

        private void ExecuteTargetScope(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale,
            MaterializedRenderValue? part = null
        )
        {
            TargetScopeDescription description = ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description;
            RenderFragmentReference input = fragment.Inputs.Single();
            // Only a scope whose transform lives in the input's own coordinates carries the caller's demand
            // back through its scale contract; an ambient-target scope already has that scale in the
            // destination matrix. This mirrors the demand resolver's replay-input step.
            EffectiveScale inputCallerScale =
                description.TransformSpace == RenderScopeTransformSpace.InputLogical
                    ? ResolveScopeInputCallerScale(description.Scale, callerScale)
                    : callerScale;
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            token.RunAndComplete(
                (
                    State: this,
                    Fragment: fragment,
                    Destination: destination,
                    Token: token,
                    InputScale: inputCallerScale,
                    Part: part
                ),
                static s => s.State.RunTargetScope(s.Fragment, s.Destination, s.Token, s.InputScale, s.Part)
            );
        }

        // The body of ExecuteTargetScope's session, apart from it so only the input replay needs a closure.
        private void RunTargetScope(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            RenderExecutionSessionToken token,
            EffectiveScale inputCallerScale,
            MaterializedRenderValue? part
        )
        {
            TargetScopeDescription description = ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description;
            RenderFragmentReference input = fragment.Inputs[0];
            Rect? parentDomain =
                fragment.Id is { } id && _resolvedExecutionDomains?.TryGetValue(id, out Rect resolvedParent) == true
                    ? resolvedParent
                    : _options.TargetDomain;
            Rect callbackBounds = TargetWriteMetadataResolver.Resolve(fragment, parentDomain) ?? fragment.Bounds;
            Rect requiredRegion = ResolveFragmentRequirement(fragment, callbackBounds);
            RenderCallbackCanvas callbackCanvas = RenderCallbackCanvas.CreateTargetAttached(
                token,
                requiredRegion,
                destination,
                CallbackCanvasCapability.TargetScope
            );
            var session = new TargetScopeSession(
                fragment.Bounds,
                _options.Intent,
                _options.Purpose,
                callbackCanvas,
                description.Resources,
                canvas =>
                {
                    if (part is null)
                        Replay(input, canvas, inputCallerScale);
                    else
                        DrawValue(part, canvas);
                }
            );
            description.Execute(session);
            session.ValidateCompletion();
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeValueReplayMap(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale
        )
        {
            if (fragment.Inputs.Length != 1)
                throw new InvalidOperationException("A value replay map requires one input stream.");

            Rect requiredRegion = ResolveFragmentRequirement(fragment, fragment.Bounds);
            if (requiredRegion.Width == 0 || requiredRegion.Height == 0)
            {
                CompleteFragmentUse(fragment.Inputs[0]);
                return [];
            }

            float requestedDensity = requestedScale?.Value
                ?? (fragment.EffectiveScale.IsUnbounded ? currentTarget.Density : fragment.EffectiveScale.Value);
            float density = RenderMaterializationDensityPolicy.Clamp(fragment, requestedDensity);
            density = ClampToActiveDeviceGrid(
                fragment.Bounds,
                EffectiveScale.At(density),
                requiresRasterApron: true
            ).Value;
            EffectiveScale scale = EffectiveScale.At(density);
            if (
                !fragment.ValueCardinality.Equals(RenderValueCardinality.Single)
                || (_depthRequiredFragments.Contains(fragment) && fragment.Inputs[0].DepthMetadata.HasValue)
            )
                return MaterializeValueReplayParts(
                    fragment,
                    currentTarget,
                    scale,
                    requestedScale ?? scale,
                    requiredRegion
                );

            PixelRect deviceBounds = RenderScaleUtilities.AddRasterApron(PixelRect.FromRect(requiredRegion, density));
            MaterializedRenderValue output = CreateOwnedValue(
                requiredRegion,
                scale,
                fragment.Bounds,
                deviceBounds,
                allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment)
            );
            output.TextPart = GetReplayTextPart(fragment.Inputs[0]);
            bool succeeded = false;
            try
            {
                using var canvas = CreateValueCanvas(output);
                using (canvas.PushTransform(output.RasterAlignmentTransform))
                {
                    ExecuteTargetScope(fragment, canvas, requestedScale ?? scale);
                }

                succeeded = true;
                return [output];
            }
            finally
            {
                if (!succeeded)
                    ReleaseUnpublished(output);
            }
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeValueReplayParts(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale scale,
            EffectiveScale callerScale,
            Rect requiredRegion
        )
        {
            // A drawable transform wraps the stream from its child's filter. Replay each part
            // into its own value so the parent's effects still see that stream in paint order.
            var description = ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description;
            RenderFragmentReference source = fragment.Inputs[0];
            EffectiveScale inputDemand = ResolveScopeInputCallerScale(description.Scale, callerScale);
            IReadOnlyList<MaterializedRenderValue> inputs = Materialize(
                source,
                currentTarget,
                source.EffectiveScale.IsUnbounded ? inputDemand : null
            );
            var results = EffectRenderValues.MapFrom(inputs);
            try
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    results.CopyClippedTextAt(i);
                    MaterializedRenderValue input = inputs[i];
                    Rect bounds = description.Bounds.TransformBounds(input.CompleteBounds);
                    Rect selected = bounds.Intersect(requiredRegion);
                    if (selected.IsEmpty)
                        continue;

                    PixelRect deviceBounds = RenderScaleUtilities.AddRasterApron(
                        PixelRect.FromRect(selected, scale.Value)
                    );
                    MaterializedRenderValue output = CreateOwnedValue(
                        selected,
                        scale,
                        bounds,
                        deviceBounds,
                        allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment)
                    );
                    output.TextPart = input.TextPart;
                    results.Add(output);
                    using var canvas = CreateValueCanvas(output);
                    using (canvas.PushTransform(output.RasterAlignmentTransform))
                        ExecuteTargetScope(fragment, canvas, callerScale, input);

                    if (_depthRequiredFragments.Contains(fragment) && input.Depth is { } sourceDepth)
                    {
                        Matrix transform = description.ResolvedTransform ?? Matrix.Identity;
                        var dstFrame = new Shaders.ShaderImageFrame(
                            output.CompleteBounds,
                            output.RasterBounds,
                            output.DeviceBounds.Size,
                            output.EffectiveScale.Value
                        );
                        if (
                            transform.IsIdentity
                            && sourceDepth.Frame.PixelSize == dstFrame.PixelSize
                            && sourceDepth.Frame.RasterBounds == dstFrame.RasterBounds
                            && sourceDepth.Frame.Scale == dstFrame.Scale
                        )
                        {
                            output.AttachDepthCopy(sourceDepth);
                        }
                        else if (Backend.GraphicsContextFactory.SharedContext is { } gfx)
                        {
                            RenderDepthSnapshot? warped = DepthTransformPasses.Transform(
                                gfx,
                                sourceDepth,
                                transform,
                                dstFrame
                            );
                            if (warped is not null)
                                output.SetDepth(warped);
                        }
                    }
                }

                results.CopyClippedTextAt(inputs.Count);
                return results;
            }
            catch
            {
                foreach (MaterializedRenderValue value in results)
                    ReleaseUnpublished(value);
                throw;
            }
            finally
            {
                CompleteFragmentUse(source);
            }
        }

        private void ExecuteRawTargetScope(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            RawTargetScopeDescription description = (
                (RawTargetScopeRenderFragmentPayload)fragment.Payload!
            ).Description;
            RenderFragmentReference input = fragment.Inputs.Single();
            // A raw scope's declared scale contract is the only statement of how its replayed input is
            // consumed, so its backward map applies unconditionally, as it does in the demand resolver.
            EffectiveScale inputCallerScale = ResolveScopeInputCallerScale(description.Scale, callerScale);
            using ImmediateCanvas view = destination.CreateExecutionView();
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            token.RunAndComplete(() =>
            {
                token.UseRawCanvas(view, canvas =>
                {
                    var session = new RawTargetScopeSession(
                        token,
                        canvas,
                        fragment.Bounds,
                        _options.Intent,
                        _options.Purpose,
                        description.Resources,
                        replayCanvas =>
                            replayCanvas.ReplayTargetScopeInput(nested => Replay(input, nested, inputCallerScale))
                    );
                    description.Execute(session);
                    session.ValidateCompletion();
                });
            });
        }

        private List<RenderExecutionInput> CreateTargetCommandExecutionInputs(
            RenderExecutionSessionToken token,
            IReadOnlyList<MaterializedRenderValue> values,
            IReadOnlyList<bool> inputReadbacks,
            List<SurfaceSnapshot.Lease> images
        )
        {
            if (inputReadbacks.Count != values.Count)
                throw new InvalidOperationException("Target-command input readback planning did not reconcile.");

            var inputs = new List<RenderExecutionInput>(values.Count);
            for (int index = 0; index < values.Count; index++)
            {
                MaterializedRenderValue value = values[index];
                var snapshot = SurfaceSnapshot.Take(value.Target.Value);
                images.Add(snapshot);
                bool requiresReadback = inputReadbacks[index];
                inputs.Add(CreateExecutionInput(token, value, snapshot.Image, requiresReadback));
            }

            return inputs;
        }

        private RenderExecutionInput CreateExecutionInput(
            RenderExecutionSessionToken token,
            MaterializedRenderValue value,
            SKImage image,
            bool requiresReadback
        )
        {
            Func<Bitmap>? createSnapshot = requiresReadback ? () => SnapshotInputForReadback(value) : null;
            return new RenderExecutionInput(
                token,
                value.Bounds,
                value.EffectiveScale,
                value.DeviceBounds,
                value.RasterBounds,
                image,
                createSnapshot
            );
        }

        private Bitmap SnapshotInputForReadback(MaterializedRenderValue value)
        {
            RecordSynchronization();
            return value.Target.Snapshot();
        }

        private Rect ResolveFragmentRequirement(RenderFragmentReference fragment, Rect completeBounds) =>
            _regions.GetFragmentRequirement(fragment).ResolveWithin(completeBounds);

        private Rect ResolveTargetAccessRequirement(RenderFragmentReference fragment, Rect completeBounds) =>
            _regions.GetTargetAccessRequirement(fragment).ResolveWithin(completeBounds);

        /// <summary>
        /// Allocates the value a layer or a layer scope draws into: only the part of <paramref name="domain"/> the
        /// request needs, at the density and on the device grid the whole domain would have.
        /// </summary>
        /// <remarks>
        /// A layer spans its content's complete extent, which keeps growing with particles that travel past the
        /// frame or a picture zoomed far into, while the request reads only what its consumers need: the frame and
        /// the margins their effects and filtering add. On the same grid, every pixel the part holds is the one the
        /// whole layer would hold. The whole domain is kept when the requirement is unknown or empty, and when
        /// something inside reads the layer's own pixels back, since such a read is not part of what the layer's
        /// consumers require of it.
        /// </remarks>
        private MaterializedRenderValue CreateLayerValue(
            RenderFragmentReference fragment,
            Rect domain,
            EffectiveScale scale,
            Vector? deviceGridOffset,
            bool allowPreviewDrop = false
        )
        {
            if (
                ResolveLayerPart(fragment, domain, scale.Value, deviceGridOffset ?? _activeDeviceGridOffset)
                is not { } part
            )
            {
                return CreateOwnedValue(
                    domain,
                    scale,
                    deviceGridOffset: deviceGridOffset,
                    allowPreviewDrop: allowPreviewDrop
                );
            }

            return CreateOwnedValue(
                part.Bounds,
                scale,
                completeBounds: domain,
                physicalDeviceBounds: part.DeviceBounds,
                deviceGridOffset: deviceGridOffset,
                physicalDeviceBoundsAreAligned: true,
                allowPreviewDrop: allowPreviewDrop
            );
        }

        private (Rect Bounds, PixelRect DeviceBounds)? ResolveLayerPart(
            RenderFragmentReference fragment,
            Rect domain,
            float scale,
            Vector gridOffset
        )
        {
            if (
                fragment.Id is not { } id
                || !_regions.FragmentRequirements.TryGetValue(id, out RequiredRegion requirement)
            )
            {
                return null;
            }

            if (_regions.TargetAccessRequirements.TryGetValue(id, out RequiredRegion targetRequirement))
                requirement = requirement.Union(targetRequirement);
            if (requirement.IsEmpty || requirement.IsFull)
                return null;

            Rect required = requirement.ResolveWithin(domain);
            if (required.Width <= 0 || required.Height <= 0)
                return null;

            PixelRect whole = PixelRect.FromRect(domain.Translate(gridOffset), scale);
            PixelRect needed = PixelRect.FromRect(required.Translate(gridOffset), scale);
            if (needed.Width <= 0 || needed.Height <= 0)
                return null;

            // A requirement mapped back through a transform can round a pixel past the domain's own edge.
            // The pool reuses a target only of the very size it asks for, so a part that moves or grows a little with
            // a camera has to keep asking for the same size, as ShaderGraphRegions windows a graph's images.
            PixelRect window = ShaderGraphRegions.Window(needed, whole.Union(needed));
            if (DeviceBoundsValidation.Covers(window, whole) || ReadsOwnTarget(fragment))
                return null;

            return (required, window);
        }

        // A part's window can reach a pixel past the domain's own edge, where the whole layer's buffer would have
        // ended and cut its content off; the same pixels have to stay out of the part.
        private static void ClipToLayerDomain(ImmediateCanvas canvas, MaterializedRenderValue value)
        {
            if (value.Bounds != value.CompleteBounds)
                canvas.ClipRectCoveringDevicePixels(value.CompleteBounds);
        }

        // Whether a fragment's inputs read back the target they draw into, through a capture, a readback command or
        // raw target work. A readback command snapshots all of its affected region, which can lie past the part a
        // request needs.
        private bool ReadsOwnTarget(RenderFragmentReference fragment)
        {
            _ownTargetReaders ??= new Dictionary<RenderFragmentReference, bool>(ReferenceEqualityComparer.Instance);
            if (_ownTargetReaders.TryGetValue(fragment, out bool known))
                return known;

            bool reads = false;
            foreach (RenderFragmentReference input in fragment.Inputs)
            {
                if (
                    input.Kind
                        is RenderFragmentKind.TargetCapture
                            or RenderFragmentKind.BuiltInBackdropCapture
                            or RenderFragmentKind.RawTargetScope
                            or RenderFragmentKind.RawTargetCommand
                    || input.Payload is TargetCommandRenderFragmentPayload { Description.Access: TargetAccess.Readback }
                    || ReadsOwnTarget(input)
                )
                {
                    reads = true;
                    break;
                }
            }

            _ownTargetReaders[fragment] = reads;
            return reads;
        }

        private Rect ResolveTargetRegion(
            TargetRegion region,
            RenderFragmentReference fragment,
            ImmediateCanvas destination
        )
        {
            return region.Kind switch
            {
                TargetRegionKind.Empty => Rect.Empty,
                TargetRegionKind.Region => region.Value,
                TargetRegionKind.Full
                    when fragment.Id is { } id && _resolvedExecutionDomains?.TryGetValue(id, out Rect domain) == true =>
                    domain,
                TargetRegionKind.Full when _options.TargetDomain is { } domain => domain,
                TargetRegionKind.Full => new Rect(default, destination.LogicalSize),
                _ => throw new InvalidOperationException("The target region is uninitialized."),
            };
        }

        private static Bitmap TakeTargetSnapshot(ref Bitmap? snapshot)
        {
            Bitmap result = snapshot
                ?? throw new InvalidOperationException("The target snapshot was already consumed.");
            snapshot = null;
            return result;
        }

        private static Bitmap SnapshotTarget(ImmediateCanvas destination, Rect requiredRegion)
        {
            using RenderTarget target = RenderTarget.GetRenderTarget(destination);
            using Bitmap snapshot = target.Snapshot();
            PixelRect targetBounds = new(0, 0, snapshot.Width, snapshot.Height);
            PixelRect sourceRegion = PixelRect
                .FromRect(requiredRegion.TransformToAABB(destination.Transform), 1)
                .Intersect(targetBounds);
            if (sourceRegion.Width == 0 || sourceRegion.Height == 0)
            {
                throw new InvalidOperationException(
                    "A target readback requirement must resolve to a non-empty region on the current target."
                );
            }

            return snapshot.ExtractSubset(sourceRegion);
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeLayer(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale
        )
        {
            Rect domain = ((LayerRenderFragmentPayload)fragment.Payload!).Domain ?? fragment.Bounds;
            EffectiveScale scale = ClampToActiveDeviceGrid(
                fragment.Bounds,
                requestedScale ?? ResolveConcreteScale(fragment)
            );
            Vector? deviceGridOffset = RequiresLocalDestructiveDeviceGrid(fragment) ? default(Vector) : null;
            MaterializedRenderValue value = CreateLayerValue(
                fragment,
                domain,
                scale,
                deviceGridOffset,
                allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment)
            );
            value.TextPart = GetReplayTextPart(fragment);
            bool collectDepth = _depthRequiredFragments.Contains(fragment);
            bool trackCoverage = collectDepth && ContainsDstOverBlend(fragment);
            RenderDepthSnapshot? accumulatedDepth = null;
            Backend.ITexture2D? accumulatedCoverage = null;
            ShaderImageFrame dstFrame = new(
                value.CompleteBounds,
                value.RasterBounds,
                value.DeviceBounds.Size,
                value.EffectiveScale.Value
            );
            bool succeeded = false;
            try
            {
                using (var canvas = CreateValueCanvas(value))
                using (canvas.PushTransform(value.RasterAlignmentTransform))
                {
                    ClipToLayerDomain(canvas, value);
                    if (
                        !collectDepth
                        && fragment.Inputs.Length == 1
                        && IsMatchingTargetLayerScope(fragment.Inputs[0], canvas, domain)
                    )
                    {
                        // The finite Layer already provides the target-layer isolation surface.
                        ReplayTargetLayerScopeIntoExistingLayer(fragment.Inputs[0], canvas, currentTarget);
                    }
                    else
                    {
                        int backdropSourceCount = _backdropSources?.Count ?? 0;
                        if (backdropSourceCount != 0)
                            _backdropSources!.Add(currentTarget);
                        SKCanvas? previousDepthCanvas = _activeLayerDepthCanvas;
                        Action<MaterializedRenderValue, ImmediateCanvas>? previousDepthCollector =
                            _activeLayerDepthCollector;
                        Action? previousDepthClear = _activeLayerDepthClear;
                        float previousLayerOpacity = _activeLayerOpacity;
                        bool previousAllowsDepthless = _activeLayerAllowsDepthlessCoverage;
                        bool previousDstOver = _activeLayerDstOver;
                        try
                        {
                            Backend.IGraphicsContext? gfx = collectDepth
                                ? Backend.GraphicsContextFactory.SharedContext
                                : null;
                            if (gfx is not null)
                            {
                                Matrix baseLayerTransform = canvas.Transform;
                                bool hasInverseBase = baseLayerTransform.TryInvert(out Matrix invBaseLayerTransform);
                                _activeLayerDepthCanvas = canvas.Canvas;
                                _activeLayerOpacity = 1f;
                                _activeLayerAllowsDepthlessCoverage = true;
                                _activeLayerDstOver = false;
                                _activeLayerDepthClear = () =>
                                {
                                    accumulatedDepth?.Dispose();
                                    accumulatedDepth = null;
                                    accumulatedCoverage?.Dispose();
                                    accumulatedCoverage = null;
                                };
                                _activeLayerDepthCollector = (inputVal, drawDestination) =>
                                {
                                    Matrix relativeTransform = hasInverseBase
                                        ? drawDestination.Transform * invBaseLayerTransform
                                        : Matrix.Identity;
                                    RenderDepthSnapshot? inputDepth = inputVal.Depth;
                                    Backend.ITexture2D? colorTex = inputVal.Target.Texture;
                                    bool preparedColor = false;
                                    ShaderImageFrame colorFrame = new(
                                        inputVal.CompleteBounds,
                                        inputVal.RasterBounds,
                                        inputVal.DeviceBounds.Size,
                                        inputVal.EffectiveScale.Value
                                    );

                                    void EnsureColorPrepared()
                                    {
                                        if (!preparedColor && colorTex is not null)
                                        {
                                            inputVal.Target.PrepareForSampling(
                                                RenderTargetSamplingIntent.BackendInterop
                                            );
                                            preparedColor = true;
                                        }
                                    }

                                    if (accumulatedDepth is null)
                                    {
                                        if (inputDepth is not null)
                                        {
                                            if (_activeLayerDstOver && accumulatedCoverage is not null)
                                            {
                                                EnsureColorPrepared();
                                                accumulatedDepth = DepthTransformPasses.CompositeOver(
                                                    gfx,
                                                    underDepth: null,
                                                    inputDepth,
                                                    colorTex,
                                                    colorFrame,
                                                    relativeTransform,
                                                    dstFrame,
                                                    _activeLayerOpacity,
                                                    dstOver: true,
                                                    underCoverage: accumulatedCoverage
                                                );
                                            }
                                            else if (
                                                relativeTransform.IsIdentity
                                                && fragment.Inputs.Length == 1
                                                && inputDepth.Frame.PixelSize == dstFrame.PixelSize
                                                && inputDepth.Frame.RasterBounds == dstFrame.RasterBounds
                                                && inputDepth.Frame.Scale == dstFrame.Scale
                                            )
                                            {
                                                accumulatedDepth = inputDepth.AddRef();
                                            }
                                            else
                                            {
                                                accumulatedDepth = DepthTransformPasses.Transform(
                                                    gfx,
                                                    inputDepth,
                                                    relativeTransform,
                                                    dstFrame
                                                );
                                            }
                                        }
                                    }
                                    else if (
                                        inputDepth is not null
                                        || (
                                            _activeLayerAllowsDepthlessCoverage
                                            && _activeLayerOpacity >= 0.5f
                                            && colorTex is not null
                                        )
                                    )
                                    {
                                        EnsureColorPrepared();
                                        RenderDepthSnapshot? composited = DepthTransformPasses.CompositeOver(
                                            gfx,
                                            accumulatedDepth,
                                            inputDepth,
                                            colorTex,
                                            colorFrame,
                                            relativeTransform,
                                            dstFrame,
                                            _activeLayerOpacity,
                                            _activeLayerDstOver,
                                            underCoverage: accumulatedCoverage
                                        );
                                        if (composited is not null)
                                        {
                                            accumulatedDepth.Dispose();
                                            accumulatedDepth = composited;
                                        }
                                    }

                                    if (trackCoverage && colorTex is not null && _activeLayerOpacity > 1e-4f)
                                    {
                                        EnsureColorPrepared();
                                        Backend.ITexture2D? updatedCoverage = DepthTransformPasses.CompositeCoverage(
                                            gfx,
                                            accumulatedCoverage,
                                            colorTex,
                                            colorFrame,
                                            relativeTransform,
                                            dstFrame,
                                            _activeLayerOpacity
                                        );
                                        if (updatedCoverage is not null)
                                        {
                                            accumulatedCoverage?.Dispose();
                                            accumulatedCoverage = updatedCoverage;
                                        }
                                    }
                                };
                            }
                            else
                            {
                                _activeLayerDepthCanvas = null;
                                _activeLayerDepthCollector = null;
                                _activeLayerDepthClear = null;
                                _activeLayerOpacity = 1f;
                                _activeLayerAllowsDepthlessCoverage = true;
                                _activeLayerDstOver = false;
                            }

                            foreach (RenderFragmentReference input in fragment.Inputs)
                            {
                                Replay(input, canvas);
                            }
                        }
                        finally
                        {
                            _activeLayerDepthCanvas = previousDepthCanvas;
                            _activeLayerDepthCollector = previousDepthCollector;
                            _activeLayerDepthClear = previousDepthClear;
                            _activeLayerOpacity = previousLayerOpacity;
                            _activeLayerAllowsDepthlessCoverage = previousAllowsDepthless;
                            _activeLayerDstOver = previousDstOver;
                            RemoveBackdropSources(backdropSourceCount);
                        }
                    }
                }

                if (accumulatedDepth is not null)
                {
                    value.SetDepth(accumulatedDepth);
                    accumulatedDepth = null;
                }

                succeeded = true;
                return [value];
            }
            finally
            {
                accumulatedDepth?.Dispose();
                accumulatedCoverage?.Dispose();
                if (!succeeded)
                    ReleaseUnpublished(value);
            }
        }

        private static bool ContainsDstOverBlend(RenderFragmentReference layerFragment)
        {
            var visited = new HashSet<RenderFragmentReference>();
            var stack = new Stack<RenderFragmentReference>();
            foreach (RenderFragmentReference input in layerFragment.Inputs)
                stack.Push(input);

            while (stack.Count > 0)
            {
                RenderFragmentReference current = stack.Pop();
                if (!visited.Add(current))
                    continue;

                if (
                    current.Kind == RenderFragmentKind.Blend
                    && current.Payload is BlendRenderFragmentPayload { BlendMode: BlendMode.DstOver }
                )
                {
                    return true;
                }

                if (current.Kind == RenderFragmentKind.Layer)
                    continue;

                foreach (RenderFragmentReference child in current.Inputs)
                    stack.Push(child);
            }

            return false;
        }

        private IReadOnlyList<MaterializedRenderValue> CaptureTarget(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget
        )
        {
            TargetCaptureDescription description = fragment.Payload switch
            {
                TargetCaptureRenderFragmentPayload payload => payload.Description,
                BuiltInBackdropCaptureRenderFragmentPayload payload => payload.Description,
                _ => throw new InvalidOperationException("The target-capture payload is invalid."),
            };
            Rect bounds =
                fragment.Kind == RenderFragmentKind.BuiltInBackdropCapture ? fragment.Bounds : description.Bounds;
            EffectiveScale scale = description.Scale.PreservesTargetSupply
                ? EffectiveScale.At(DeviceGridAlignment.ResolveLocalDensity(currentTarget))
                : ResolveConcreteScale(fragment);
            scale = ClampToActiveDeviceGrid(bounds, scale);
            MaterializedRenderValue value = CreateOwnedValue(
                bounds,
                scale,
                allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment)
            );
            bool succeeded = false;
            try
            {
                using (var canvas = CreateValueCanvas(value))
                using (canvas.PushTransform(value.RasterAlignmentTransform))
                {
                    canvas.ClipRect(bounds);
                    bool capturesBackingTarget =
                        fragment.Id is { } fragmentId && _regions.BackingTargetBackdropCaptures.Contains(fragmentId);
                    if (fragment.Kind == RenderFragmentKind.BuiltInBackdropCapture)
                    {
                        if (_backdropSources is not null)
                        {
                            foreach (ImmediateCanvas backdropSource in _backdropSources)
                            {
                                if (_excludedBackdropSources?.Contains(backdropSource.Canvas) != true)
                                    DrawTargetIntoCapture(backdropSource, canvas, capturesBackingTarget);
                            }
                        }
                    }

                    if (
                        fragment.Kind != RenderFragmentKind.BuiltInBackdropCapture
                        || _excludedBackdropSources?.Contains(currentTarget.Canvas) != true
                    )
                        DrawTargetIntoCapture(currentTarget, canvas, capturesBackingTarget);
                }

                succeeded = true;
                return [value];
            }
            finally
            {
                if (!succeeded)
                    ReleaseUnpublished(value);
            }
        }

        private void ReplayTargetLayerScope(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale
        )
        {
            Rect domain = ResolveTargetLayerScopeDomain(fragment, destination);
            if (domain.Width == 0 || domain.Height == 0)
                return;

            EffectiveScale scale = EffectiveScale.At(destination.Density);
            Vector deviceGridOffset = RequiresLocalDestructiveDeviceGrid(fragment)
                ? default
                : DeviceGridAlignment.ResolveLogicalOffset(destination);
            scale = ClampToDeviceGrid(domain, scale, deviceGridOffset);
            MaterializedRenderValue value = CreateLayerValue(fragment, domain, scale, deviceGridOffset);
            try
            {
                using (var canvas = CreateValueCanvas(value))
                using (canvas.PushTransform(value.RasterAlignmentTransform))
                {
                    ClipToLayerDomain(canvas, value);
                    ReplayScopeInputs(fragment, canvas, destination, callerScale);
                }

                DrawValue(value, destination);
            }
            finally
            {
                ReleaseUnpublished(value);
            }
        }

        private Rect ResolveTargetLayerScopeDomain(RenderFragmentReference fragment, ImmediateCanvas destination) =>
            ResolveTargetRegion(
                ((TargetLayerScopeRenderFragmentPayload)fragment.Payload!).Region,
                fragment,
                destination
            );

        private bool IsMatchingTargetLayerScope(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            Rect domain
        ) =>
            fragment.Kind == RenderFragmentKind.TargetLayerScope
            && ResolveTargetLayerScopeDomain(fragment, destination) == domain;

        private void ReplayTargetLayerScopeIntoExistingLayer(
            RenderFragmentReference scope,
            ImmediateCanvas destination,
            ImmediateCanvas backdropSource
        )
        {
            ExecuteReplayIsland(scope, () => ReplayScopeInputs(scope, destination, backdropSource, callerScale: null));
        }

        // Replays a target layer scope's inputs into target, with backdropSource beneath them for the backdrop
        // captures they take. A scope that does not contribute to the backdrop keeps target out of those captures.
        // Without a caller scale, each input is replayed at the scale target's density asks of it.
        private void ReplayScopeInputs(
            RenderFragmentReference scope,
            ImmediateCanvas target,
            ImmediateCanvas backdropSource,
            EffectiveScale? callerScale
        )
        {
            int backdropSourceCount = _backdropSources?.Count ?? 0;
            (_backdropSources ??= []).Add(backdropSource);
            bool excludeBackdrop =
                !((TargetLayerScopeRenderFragmentPayload)scope.Payload!).ContributesToBackdrop
                && (_excludedBackdropSources ??= []).Add(target.Canvas);
            try
            {
                foreach (RenderFragmentReference input in scope.Inputs)
                {
                    if (callerScale is { } scale)
                        Replay(input, target, scale);
                    else
                        Replay(input, target);
                }
            }
            finally
            {
                RemoveBackdropSources(backdropSourceCount);
                if (excludeBackdrop)
                    _excludedBackdropSources!.Remove(target.Canvas);
            }
        }

        private static void DrawTargetIntoCapture(
            ImmediateCanvas sourceCanvas,
            ImmediateCanvas captureCanvas,
            bool capturesBackingTarget
        )
        {
            using RenderTarget source = RenderTarget.GetRenderTarget(sourceCanvas);
            if (capturesBackingTarget)
            {
                float sourceDensity = sourceCanvas.SurfaceDensity;
                captureCanvas.DrawRenderTargetScaledWithoutFlush(
                    source,
                    new Rect(
                        sourceCanvas.DeviceOrigin.X / sourceDensity,
                        sourceCanvas.DeviceOrigin.Y / sourceDensity,
                        source.Width / sourceDensity,
                        source.Height / sourceDensity
                    )
                );
                return;
            }

            // Target-local captures are authored in the target's logical space, so place the surface
            // through the inverse of its transform. A singular transform has no visible local pixels.
            if (!DeviceGridAlignment.TryResolveSurfaceToLogical(sourceCanvas, out Matrix toLocal))
                return;

            using (captureCanvas.PushTransform(toLocal))
            {
                captureCanvas.DrawRenderTargetScaledWithoutFlush(source, new Rect(0, 0, source.Width, source.Height));
            }
        }

        private void RemoveBackdropSources(int count)
        {
            if (_backdropSources is null || _backdropSources.Count <= count)
                return;

            _backdropSources.RemoveRange(count, _backdropSources.Count - count);
            if (_backdropSources.Count == 0)
                _backdropSources = null;
        }

        private static bool RequiresLocalDestructiveDeviceGrid(RenderFragmentReference fragment)
        {
            if (
                fragment.Kind == RenderFragmentKind.Blend
                && fragment.Payload is BlendRenderFragmentPayload payload
                && BlendModeRenderNode.RequiresFullTargetRegion(payload.BlendMode)
            )
            {
                return payload.BlendMode switch
                {
                    BlendMode.DstIn => fragment.Inputs.Any(RequiresLocalDestructiveDeviceGrid),
                    BlendMode.DstOut => !CanReplayWithDirectDstOut(fragment.Inputs.Single()),
                    _ => true,
                };
            }

            return fragment.Inputs.Any(RequiresLocalDestructiveDeviceGrid);
        }

        private static bool CanReplayWithDirectDstOut(RenderFragmentReference fragment)
        {
            return fragment.Kind switch
            {
                RenderFragmentKind.OpaqueSource => ((OpaqueRenderFragmentPayload)fragment.Payload!)
                    .Description
                    .SupportsDirectDstOut,
                RenderFragmentKind.TargetScope => fragment.Inputs.All(CanReplayWithDirectDstOut),
                RenderFragmentKind.Opacity => ((OpacityRenderFragmentPayload)fragment.Payload!).Opacity == 1f
                    && fragment.Inputs.All(CanReplayWithDirectDstOut),
                _ => false,
            };
        }
    }
}
