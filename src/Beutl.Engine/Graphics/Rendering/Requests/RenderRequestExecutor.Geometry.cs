using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private IReadOnlyList<MaterializedRenderValue> ExecuteGeometry(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
            => ExecuteOnDeviceGrid(
                currentTarget,
                () => ExecuteGeometryCore(fragment, currentTarget, requestedScale));

        private IReadOnlyList<MaterializedRenderValue> ExecuteGeometryCore(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
        {
            if (fragment.Inputs.Length != 1)
                throw new InvalidOperationException("A Geometry fragment requires exactly one input stream.");

            GeometryDescription description = ((GeometryRenderFragmentPayload)fragment.Payload!).Description;
            EffectiveScale requestScale = requestedScale
                ?? (!fragment.EffectiveScale.IsUnbounded
                    ? fragment.EffectiveScale
                    : EffectiveScale.At(currentTarget.Density));
            IReadOnlyList<MaterializedRenderValue> inputs = Materialize(
                fragment.Inputs[0],
                currentTarget,
                fragment.Inputs[0].EffectiveScale.IsUnbounded
                    ? ResolveInputCallerScale(description.InputDemand, 0, requestScale)
                    : null);
            var results = EffectRenderValues.MapFrom(inputs);
            try
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    results.CopyClippedTextAt(i);
                    MaterializedRenderValue input = inputs[i];
                    Rect outputBounds = description.Bounds.TransformBounds(input.CompleteBounds);
                    if (outputBounds.Width == 0 || outputBounds.Height == 0)
                        continue;

                    Rect requiredRegion = ResolveFragmentRequirement(fragment, outputBounds);
                    if (requiredRegion.Width == 0 || requiredRegion.Height == 0)
                        continue;

                    float density = requestScale.Value;
                    density = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                        outputBounds.Translate(_activeDeviceGridOffset),
                        density);
                    EffectiveScale outputScale = EffectiveScale.At(density);
                    MaterializedRenderValue output = CreateOwnedValue(
                        requiredRegion,
                        outputScale,
                        outputBounds,
                        allowPreviewDrop: true);
                    output.TextPart = input.TextPart;
                    bool keepOutput = false;
                    try
                    {
                        Rect? finalBounds = ExecuteGeometryElement(
                            fragment,
                            description,
                            input,
                            output,
                            outputBounds,
                            requiredRegion);
                        if (finalBounds is not { Width: > 0, Height: > 0 } selectedBounds)
                            continue;

                        if (selectedBounds != requiredRegion)
                        {
                            MaterializedRenderValue cropped = CropValue(
                                output,
                                selectedBounds,
                                allowPreviewDrop: true);
                            ReleaseUnpublished(output);
                            output = cropped;
                        }

                        results.Add(output);
                        keepOutput = true;
                    }
                    finally
                    {
                        if (!keepOutput)
                            ReleaseUnpublished(output);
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
                CompleteFragmentUse(fragment.Inputs[0]);
            }
        }

        private Rect? ExecuteGeometryElement(
            RenderFragmentReference fragment,
            GeometryDescription description,
            MaterializedRenderValue input,
            MaterializedRenderValue output,
            Rect outputBounds,
            Rect requiredRegion)
        {
            using SurfaceSnapshot.Lease inputSnapshot = SurfaceSnapshot.Take(input.Target.Value);
            SKImage inputImage = inputSnapshot.Image;
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            return token.RunAndComplete<Rect?>(
                () =>
                {
                    Func<Bitmap>? createSnapshot = description.RequiresReadback
                        ? () => SnapshotInputForReadback(input)
                        : null;
                    var executionInput = new RenderExecutionInput(
                        token,
                        input.Bounds,
                        input.EffectiveScale,
                        input.DeviceBounds,
                        input.RasterBounds,
                        inputImage,
                        createSnapshot);
                    var callbackCanvas = new RenderCallbackCanvas(
                        token,
                        output.EffectiveScale.Value,
                        requiredRegion,
                        output.DeviceBounds,
                        () => CreateExecutorCanvas(
                            output.Target,
                            output.EffectiveScale.Value,
                            _options.MaxWorkingScale,
                            output.RasterBounds.Size,
                            _options.Intent,
                            output.DeviceBounds.Position),
                        CallbackCanvasCapability.Draw,
                        rasterBounds: output.RasterBounds);
                    var session = new GeometrySession(
                        executionInput,
                        outputBounds,
                        _options.OutputScale,
                        _options.MaxWorkingScale,
                        _options.Intent,
                        _options.Purpose,
                        callbackCanvas,
                        description.Resources);
                    description.Render(session);
                    if (session.IsOutputDiscarded)
                        return null;

                    return session.OutputBounds.Intersect(requiredRegion);
                });
        }

        private MaterializedRenderValue CropValue(
            RenderFragmentReference fragment,
            MaterializedRenderValue source,
            Rect selectedBounds)
            => CropValue(
                source,
                selectedBounds,
                _previewDropEligibleMaterializations.Contains(fragment));

        private MaterializedRenderValue CropValue(
            MaterializedRenderValue source,
            Rect selectedBounds,
            bool allowPreviewDrop)
        {
            EffectiveScale scale = ClampToDeviceGrid(selectedBounds, source.EffectiveScale, source.DeviceGridOffset);
            MaterializedRenderValue cropped = CreateOwnedValue(
                selectedBounds,
                scale,
                source.CompleteBounds,
                deviceGridOffset: source.DeviceGridOffset,
                allowPreviewDrop: allowPreviewDrop);
            cropped.TextPart = source.TextPart;
            bool succeeded = false;
            try
            {
                Vector rasterTranslation = DeviceGridAlignment.ResolveRasterTranslation(
                    cropped.DeviceBounds,
                    cropped.DeviceGridOffset,
                    cropped.EffectiveScale.Value);
                using var canvas = CreateExecutorCanvas(
                    cropped.Target,
                    cropped.EffectiveScale.Value,
                    _options.MaxWorkingScale,
                    cropped.RasterBounds.Size,
                    _options.Intent,
                    cropped.DeviceBounds.Position);
                using (canvas.PushTransform(Matrix.CreateTranslation(
                           rasterTranslation.X,
                           rasterTranslation.Y)))
                {
                    canvas.ClipRectCoveringDevicePixels(selectedBounds);
                    canvas.DrawRenderTargetScaledWithoutFlush(source.Target, source.RasterBounds);
                }
                succeeded = true;
                return cropped;
            }
            finally
            {
                if (!succeeded)
                    ReleaseUnpublished(cropped);
            }
        }

        private IReadOnlyList<MaterializedRenderValue> InvokeOpaque(
            RenderFragmentReference fragment,
            OpaqueRenderDescription description,
            IReadOnlyList<MaterializedRenderValue> inputs,
            IReadOnlyList<bool> inputReadbacks,
            IList<RenderExecutionInputRange> inputRanges,
            Rect outputBounds,
            EffectiveScale declaredScale,
            RenderValueCardinality cardinality)
        {
            Rect requiredRegion = ResolveFragmentRequirement(fragment, outputBounds);
            if (requiredRegion.Width == 0 || requiredRegion.Height == 0)
                return [];

            var inputImages = new List<SurfaceSnapshot.Lease>();
            var executionInputs = new List<RenderExecutionInput>(inputs.Count);
            var outputLeases = new Dictionary<OpaqueRenderOutput, MaterializedRenderValue>(
                ReferenceEqualityComparer.Instance);
            var published = new List<MaterializedRenderValue>();
            bool succeeded = false;
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            try
            {
                IReadOnlyList<MaterializedRenderValue> result = token.RunAndComplete(
                    () =>
                    {
                        for (int inputIndex = 0; inputIndex < inputs.Count; inputIndex++)
                        {
                            MaterializedRenderValue input = inputs[inputIndex];
                            bool requiresReadback = inputReadbacks[inputIndex];
                            var snapshot = SurfaceSnapshot.Take(input.Target.Value);
                            inputImages.Add(snapshot);
                            executionInputs.Add(CreateExecutionInput(token, input, snapshot.Image, requiresReadback));
                        }

                        // A source whose rasterization reaches outside the bounds it publishes declares the
                        // extra room here rather than publishing the wider rectangle, which would move it.
                        Thickness rasterOutset = fragment.Kind == RenderFragmentKind.OpaqueSource
                            ? description.Bounds.RasterOutset
                            : default;
                        bool preserveRasterApron = description.HasDirectReplayMaterializationContract
                                                   && fragment.Kind == RenderFragmentKind.OpaqueSource;
                        float density = ResolveOpaqueWorkingDensity(
                            fragment,
                            inputs,
                            declaredScale,
                            outputBounds,
                            rasterOutset,
                            preserveRasterApron);

                        var session = new OpaqueRenderSession(
                            token,
                            executionInputs,
                            inputRanges,
                            outputBounds,
                            new RenderPlacement(requiredRegion, EffectiveScale.At(density), _activeDeviceGridOffset),
                            _options.OutputScale,
                            _options.MaxWorkingScale,
                            _options,
                            description.Resources,
                            (owner, logicalBounds, requestedOutputDensity) =>
                            {
                                float outputDensity = requestedOutputDensity is { } requested
                                    ? Math.Min(requested, _options.MaxWorkingScale)
                                    : density;
                                if (requestedOutputDensity.HasValue)
                                {
                                    Rect densityBounds = logicalBounds
                                        .Inflate(rasterOutset)
                                        .Translate(_activeDeviceGridOffset);
                                    outputDensity = preserveRasterApron
                                        ? BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToRasterApron(
                                            densityBounds,
                                            outputDensity)
                                        : BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                                            densityBounds,
                                            outputDensity);
                                }

                                EffectiveScale outputScale = EffectiveScale.At(outputDensity);
                                Rect rasterFootprint = logicalBounds.Inflate(rasterOutset);
                                PixelRect? physicalDeviceBounds = preserveRasterApron
                                    ? RenderScaleUtilities.AddRasterApron(
                                        PixelRect.FromRect(rasterFootprint, outputDensity))
                                    : rasterOutset == default
                                        ? null
                                        : PixelRect.FromRect(rasterFootprint, outputDensity);
                                MaterializedRenderValue value = CreateOwnedValue(
                                    logicalBounds,
                                    outputScale,
                                    outputBounds,
                                    physicalDeviceBounds,
                                    allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment));
                                value.TextPart = ((OpaqueRenderFragmentPayload)fragment.Payload!).TextPart;
                                var canvas = new RenderCallbackCanvas(
                                    token,
                                    outputDensity,
                                    logicalBounds,
                                    value.DeviceBounds,
                                    () => CreateExecutorCanvas(
                                        value.Target,
                                        outputDensity,
                                        _options.MaxWorkingScale,
                                        value.RasterBounds.Size,
                                        _options.Intent,
                                        value.DeviceBounds.Position),
                                    CallbackCanvasCapability.Draw,
                                    rasterBounds: value.RasterBounds);
                                var output = new OpaqueRenderOutput(
                                    owner,
                                    canvas,
                                    _ => ReleaseUnpublished(value));
                                outputLeases.Add(output, value);
                                return output;
                            },
                            output =>
                            {
                                MaterializedRenderValue value = outputLeases[output];

                                // Empty bounds mean no output; publishing would request an invalid zero-extent crop.
                                if (output.Placement.LogicalBounds.Width <= 0 || output.Placement.LogicalBounds.Height <= 0)
                                    return;

                                if (value.Bounds != output.Placement.LogicalBounds)
                                {
                                    MaterializedRenderValue cropped = CropValue(
                                        value,
                                        output.Placement.LogicalBounds,
                                        allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment));
                                    ReleaseUnpublished(value);
                                    outputLeases[output] = cropped;
                                    value = cropped;
                                }
                                published.Add(value);
                            },
                            requiresDepth: _depthRequiredFragments.Contains(fragment),
                            attachDepth: (output, graphicsContext, sourceDepth, metadata) =>
                            {
                                MaterializedRenderValue value = outputLeases[output];
                                float scale = value.EffectiveScale.Value;
                                Rect depthRaster = new(
                                    value.RasterBounds.X,
                                    value.RasterBounds.Y,
                                    sourceDepth.Width / scale,
                                    sourceDepth.Height / scale);
                                var depthFrame = new Shaders.ShaderImageFrame(
                                    value.CompleteBounds,
                                    depthRaster,
                                    new PixelSize(sourceDepth.Width, sourceDepth.Height),
                                    scale);
                                value.SetDepth(RenderDepthSnapshot.CopyFrom(
                                    graphicsContext,
                                    sourceDepth,
                                    depthFrame,
                                    metadata));
                            });

                        description.Execute(session);
                        ValidateOutputCount(cardinality, published.Count);
                        if (description.BackendBoundary != RenderBackendBoundary.None && published.Count != 0)
                        {
                            RecordSynchronization();
                        }
                        return published.ToArray();
                    });
                succeeded = true;
                return result;
            }
            finally
            {
                foreach (SurfaceSnapshot.Lease snapshot in inputImages)
                    snapshot.Dispose();

                foreach (MaterializedRenderValue value in outputLeases.Values)
                {
                    if (!succeeded || !published.Contains(value))
                        ReleaseUnpublished(value);
                }
            }
        }

        private float ResolveOpaqueWorkingDensity(
            RenderFragmentReference fragment,
            IReadOnlyList<MaterializedRenderValue> inputs,
            EffectiveScale declaredScale,
            Rect outputBounds,
            Thickness rasterOutset,
            bool preserveRasterApron)
        {
            float density = declaredScale.IsUnbounded
                ? RenderScaleUtilities.ResolveWorkingScale(
                    inputs.SelectToArray(static value => value.EffectiveScale),
                    _options.OutputScale,
                    _options.MaxWorkingScale)
                : declaredScale.Value;
            density = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                outputBounds.Inflate(rasterOutset).Translate(_activeDeviceGridOffset),
                density);
            density = RenderMaterializationDensityPolicy.Clamp(
                fragment,
                density);
            if (preserveRasterApron)
            {
                density = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToRasterApron(
                    outputBounds.Inflate(rasterOutset).Translate(_activeDeviceGridOffset),
                    density);
            }

            return density;
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeExternal(
            RenderFragmentReference fragment)
        {
            var payload = (MaterializedInputRenderFragmentPayload)fragment.Payload!;
            MaterializedInputDescription description = payload.Description;
            MaterializedRenderValue value = description.Target.Registry.Use(
                description.Target,
                target =>
                {
                    description.ValidateTargetDeviceSize(target);
                    return CreateOwnedShallowCopy(
                        target,
                        description.Placement.LogicalBounds,
                        description.Placement.Scale,
                        description.Placement.DeviceBounds,
                        description.Placement.DeviceGridOffset);
                });
            _ownedValues.Add(value);
            return [value];
        }

    }
}
