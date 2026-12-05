# Resolution-independent rendering

Beutl renders in logical coordinates and scales to device pixels at the root, so the editor can preview at
a reduced scale and export at a supersampled one. This guide is for authors of drawables, filter effects,
brushes, shaders, and custom render nodes.

## The three scales

| Scale | Where to read it | Meaning |
|---|---|---|
| **Output scale `s_out`** | `Renderer.OutputScale`, `RenderNodeContext.OutputScale` | Device pixels per logical unit at the final target. `1.0` means logical equals device. |
| **Effective scale** | `RenderFragmentHandle.TryGetMetadata(out RenderFragmentMetadata)`, then `EffectiveScale` | The density a recorded fragment's pixels exist at. Vector fragments are `Unbounded`; bitmap fragments report `At(scale)`. |
| **Working scale `w`** | `FilterEffectContext.WorkingScale`, `CustomFilterEffectContext.WorkingScale` | The density a buffer-allocating effect runs at, resolved from its inputs as described below. |

## What most authors need to do: nothing

The root `Matrix.CreateScale(s_out)` transform scales vector geometry, text, strokes, and the Skia-backed
`FilterEffectContext` primitives (`Blur`, `DropShadow`, `Dilate`, `Erode`, `Transform`, color matrices, …).
If an effect is built from those primitives, or a drawable draws plain geometry and text, **do not multiply
anything by a scale**: the transform already handles it, and a manual `× w` scales the result twice.

## Which values to convert

The coordinate space a value lives in decides the rule, not the value's type:

| Coordinate space | Rule | Examples |
|---|---|---|
| Logical geometry drawn under the canvas transform | Leave unchanged | shape and path coordinates, pen thickness and dashes, gradient points, blur sigma, drop-shadow offset, a dilate radius passed to a Skia primitive |
| Device-buffer sizes, device-space shader values, device pixel indexing | Multiply by `w` once | the size of a buffer you allocate, an absolute pixel literal in a pixel loop or shader (tile size, displacement amount) |
| Geometry read back from device pixels | Divide by `w` | contour vertices traced from a device alpha mask |
| Values that are not lengths | Leave unchanged | color, angle, percentage, ratio, `RelativePoint`, `RelativeRect`, blend mode, count, enum |

`PerlinNoiseBrush.BaseFrequencyX` and `BaseFrequencyY` follow the canvas transform and are left unchanged.
Text is re-shaped at the device font size rather than scaled as a bitmap.

## Working scale

An effect runs at `w = min(max(s_out, densest bitmap input), MaxWorkingScale)`:

- Vector-only inputs (`Unbounded`) leave `w` at `s_out`. A denser bitmap raises it, so a high-resolution
  source keeps its detail through the effect: `s_out` is a floor, not a ceiling.
- `MaxWorkingScale` is the global ceiling: `2 × s_out` in the editor preview and unbounded in export.
- A per-buffer dimension limit (16384 px per axis, or the device's smaller attachment limit) can lower the
  density of an individual buffer further. `BufferDimensionBudget.ClampWorkingScale` applies it, and
  `CustomFilterEffectContext.ResolveTargetDensity` returns the density of a buffer a custom effect is about to
  allocate.

Reading the scale while authoring:

- `FilterEffectContext.TryGetWorkingScale(out float)` returns the nominal working scale when the effect has one
  concrete input. It returns `false` while the input is unresolved or when several input branches may run at
  different densities, and the `WorkingScale` getter throws in that case. Record scale-independent structure
  then, and do device-pixel math in the execution-time shader, geometry, or custom-effect callback.
- In a `CustomEffect` callback, `CustomFilterEffectContext.CreateTarget(bounds)` allocates a device buffer of
  `ceil(bounds × w)` pixels at every density, including `1`, so fractional edges keep their partly covered pixels;
  `CustomFilterEffectContext.DeviceBufferSize(bounds, density)` returns the same size. `Open` returns a canvas
  that already applies `CreateScale(density)`, so logical content is drawn directly. For device-pixel work,
  wrap the drawing in `canvas.PushDeviceSpace()` and scale literals by the target's actual density,
  `target.Scale.Value`, which can be lower than `WorkingScale` after the per-buffer limit.
- A `CustomEffect` callback run by the renderer cannot launch another `RenderNodeRenderer`, including through
  `DrawDrawable` or `DrawNode` on a canvas from `Open`; such a call throws `InvalidOperationException`.
  Record the drawable into a `RenderNode` and render it with
  `CustomFilterEffectContext.ExecutionContext.RenderDependency(root, identity, domain)`, then draw the returned
  image. The dependency shares the request's allocation, working density, cancellation and cycle detection.
  A repeated identity reuses the image only within the same recorded effect, never across effects.
  `ExecutionContext` is null when the effect runs outside the renderer.
- `FilterEffectContext.ContinuationEffect` hands its callback the `FilterEffectContinuation` of the operations
  recorded after it, to run any number of times. `TargetEffect` hands its callback a `CompositionTargetAccess`
  to capture or replace the composition target beneath it. The resource recording them must return true from
  `ControlsContinuation` or `MayAccessTarget` respectively, for every evaluation time; the engine splits chains
  and routes target work from these declarations before recording, so an undeclared recording throws.
  A composite effect applies its children with `FilterEffectContext.Apply(resource)`; `Resource.ApplyTo` is
  protected.

The built-in effects follow these rules; for example, Mosaic multiplies its tile size by `w`, and the SKSL
and GLSL script effects pass `w` to shaders.

### Keeping the content's sub-pixel position

Register callbacks that copy, crop, extend, or paint over content in place with
`FilterEffectContext.CustomEffectKeepingPlacement`. Inputs laid out for the callback cover every device pixel
the content touches. Their `Bounds` describe that footprint in logical coordinates, and `ContentBounds ?? Bounds`
gives the logical bounds to use for content-relative drawing. On a canvas from `Open`, subtract `Bounds.Position`
from the content position to get its origin within the buffer. Keep copies and cuts aligned to whole device pixels.
A render segment containing a regular custom callback uses the usual grid snapping.

For a same-size replacement, `CreateTargetLike` retains the physical footprint. Set the replacement's
`ContentBounds` to carry the original logical bounds through to later operations.

```csharp
context.CustomEffectKeepingPlacement(0, static (_, execution) =>
{
    for (int i = 0; i < execution.Targets.Count; i++)
    {
        EffectTarget source = execution.Targets[i];
        EffectTarget replacement = execution.CreateTargetLike(source);
        if (replacement.IsEmpty)
        {
            replacement.Dispose();
            continue;
        }

        try
        {
            using (ImmediateCanvas canvas = execution.Open(replacement))
                source.Draw(canvas);

            replacement.ContentBounds = source.ContentBounds;
            execution.Targets[i] = replacement;
        }
        catch
        {
            replacement.Dispose();
            throw;
        }
    }
}, static (_, bounds) => bounds);
```

The bounds transform receives and returns logical bounds. Use the overload without a bounds transform
when the output bounds can only be determined during execution.

### Choosing a different working scale

There is no per-effect policy setting. An effect that needs a different density, such as clamping to the
output for performance or oversampling, returns a `FilterEffectRenderNode` subclass from `CreateRenderNode()`
and overrides `GetWorkingScaleContract()`:

```csharp
public partial class Resource
{
    public override FilterEffectRenderNode CreateRenderNode() => new OutputScaleRenderNode(this);
}

private sealed class OutputScaleRenderNode(FilterEffect.Resource resource) : FilterEffectRenderNode(resource)
{
    // Runs at the output density even when a denser bitmap feeds the effect.
    private static readonly RenderScaleContract s_scale =
        RenderScaleContract.Custom(static context => context.OutputScale);

    protected override RenderScaleContract? GetWorkingScaleContract() => s_scale;
}
```

The callback must be pure and return a finite positive density. It receives the input supplies, the output
bounds, `s_out`, and `MaxWorkingScale` through `RenderScaleContext`. Its result is capped by `MaxWorkingScale`
and the per-buffer limit, but it is not raised to `s_out`. Override `Process` only when the effect needs a
different topology, not merely a different density.

## Evaluating an effect input at another time

An effect resource can override `UsesInputEvaluation`, `PrepareInput` and `RenderInput` to sample its
input before drawing. Call `input.Evaluate(time)` in `PrepareInput` and retain the returned
`FilterEffectInputSample` objects for `RenderInput`. Return `true` from preparation to supply the
replacement drawing. An ordinary `ApplyTo` effect needs none of these hooks. Draw and measure an evaluated
drawable through `Drawable.Resource.Render` and `Drawable.Resource.Measure`: `RenderCore` is only the override
point and skips the replacement.

`input.EvaluationContext` captures the input's clock and its `Conditions`: effective output `FrameRate`,
proxy policy, target domain, scene queries and cancellation token. Sample times use that clock, including any enclosing time
controller mapping. Each sample owns independent resources and replays the flow actually consumed by
the source. Its effect prefix stops at the authored occurrence, including through groups and presenters;
its own effect and suffix are not reconciled again. When a reference switches to a chain without that
occurrence, the new chain is evaluated, stopping at any active sampling ancestor to prevent recursion.

`sample.Draw(graphics)` records an isolated value with the sampled transform, opacity and preceding
effects in the drawable's **parent coordinates**. The engine runs following effects on the replacement
once, then composites the owning blend mode once. For weighted accumulation, an effect can wrap each
`Draw` in `PushBlendMode(BlendMode.Plus)` and `PushOpacity(weight)`. Do not reapply the current drawable's
transform or opacity, and do not clip the result to its current bounds. Sample bounds participate in
normal render measurement, including content outside the current drawable's footprint.

For a custom execution callback, `RenderExecutionContext.RenderDependency(sample, availableSize, domain)`
renders the same sample through the current request's allocator, working density and dependency cache.
Choose a finite, non-empty parent-coordinate domain covering the required input, and dispose the returned image lease.
`sample.CreateRenderNode` also exposes the recording without creating another renderer. The caller owns
the returned node and must dispose it before the source's next reconciliation.

The engine owns the input context and its samples until the source's next reconciliation or disposal.
Never retain a sample or its resource across that boundary: the next preparation reevaluates it in place
for the new sample nearest its offset from the clock, so a video source keeps its decoder open and
continues from its previous position. Host integrations override
`CompositionContext.CreateEvaluationSession` to isolate their caches while retaining the source document
snapshot. `CompositionEvaluationSession.Update`, which runs again whenever a session is reused, takes the
source's `Conditions` as one value. `SceneCompositor` implements this for preview and export. Evaluate all samples during preparation
so their dependencies, bounds and 3D requirements are known before recording. Cancellation discards the
incomplete evaluation or render request; an effect should allow `OperationCanceledException` to propagate.

## Sources, brushes, and custom render nodes

- **Bitmap sources.** A decoded image or video reports the density its pixels exist at, separately from its
  logical footprint. A proxy reports its reduced density (the proxy's long edge divided by the original's).
  Mixed-density compositing resamples bitmaps through `ImmediateCanvas.DrawRenderTargetScaled` and
  `DrawSurfaceScaled`.
- **Tile and drawable brushes.** `BrushConstructor` rasterizes `TileBrush` and `DrawableBrush` content at the
  canvas density (`ImmediateCanvas.Density`), so fills stay sharp at `s_out > 1` without author action. Solid,
  gradient, and Perlin brushes are resolution-independent shaders.
- **3D scenes.** A 3D scene renders at the output scale, capped by `MaxWorkingScale` and the per-buffer limit,
  and reports that density, so it stays sharp in supersampled export.
- **Reporting a density.** `EffectiveScale.At(scale)` throws on a non-finite or non-positive value. A density
  derived from animatable geometry can become `NaN` or infinite for a collapsed or off-screen bound, so record
  it with `EffectiveScale.AtOrUnbounded(scale)`, which falls back to `Unbounded`, or guard the value first.
  When the density derives from an input, declare it with `RenderScaleContract.MapInputSupply` so the output
  demand is carried back to that input.

## Custom shaders (SKSL / GLSL)

Shader resolution values are device pixels of the scaled target, and a separate value carries the scale:

| Effect | Device-pixel values | Scale |
|---|---|---|
| SKSL | `width`, `height`, `iResolution` (declare it as `uniform float2`), and `fragCoord` | `uniform float iScale` |
| GLSL | push constants `width` and `height` | push constant `scale` |

The scale is the density the buffer was actually allocated at, so it agrees with the pixels the shader
iterates. A shader that does not read it behaves as if the scale were `1.0`.

- Normalized coordinates (`fragCoord / iResolution` in SKSL, the default normalized `fragCoord` in GLSL) need
  no change.
- Multiply an authored logical length by the scale before using it as a device-pixel value: `10.0 * iScale`
  in SKSL, or `10.0 * pc.scale` in GLSL.
- A script written before resolution-independent rendering that treated these values as logical pixels must
  convert them back with the scale:

```skia
uniform float2 iResolution;  // device px
uniform float iScale;        // device px per logical px

float2 shaderGridLogicalSize = iResolution / iScale;
float2 shaderGridLogicalCoord = fragCoord / iScale;
```

```glsl
vec2 deviceSize = vec2(pc.width, pc.height);
vec2 shaderGridLogicalSize = deviceSize / pc.scale;
vec2 shaderGridLogicalCoord = (fragCoord * deviceSize) / pc.scale;
```

These values describe the rounded shader grid, not the exact authored bounds. Buffers are allocated as
`ceil(bounds × scale)`, so a 101 px target at scale `0.5` reports 51 device px,
which converts back to 102 logical px. Keep center and edge math normalized when it must follow the exact bounds; the script values do
not expose them.

## Scale 1.0 and testing

Every scale-aware path keeps an exact `scale == 1` short-circuit, so at `s_out = 1.0` vector content, text,
Skia filters, and unscaled bitmaps are drawn without resampling. Keep that short-circuit in new scale-aware
code. A scaled bitmap that feeds an effect is still rasterized at its supply density, so do not rely on
byte-identical output in that case.

The golden suite under `tests/Beutl.UnitTests/Engine/Graphics/Rendering/Golden/` covers this behavior. It runs
when a Vulkan implementation (MoltenVK or SwiftShader) is available and calls `Assert.Ignore` otherwise.
