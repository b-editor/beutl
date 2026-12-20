# Beutl.Engine contributor guide

This subtree is the **rendering / scene-graph core**. Nothing else in the solution may depend on the UI layer from here. Keep the dependency arrow pointing only toward `Beutl.Core`, `Beutl.Threading`, `Beutl.Configuration`, `Beutl.Language`.

## What lives here

- `Graphics/` — 2D drawables, shapes, filter effects, and the `ImmediateCanvas` drawing surface
- `Graphics/Rendering/` — `RenderNode` tree recorded for each render request; nodes are **structurally immutable per frame** — do not mutate fields after a node is added to its parent in the same frame
- `Graphics3D/` — 3D pipeline, mesh / material / camera
- `Animation/` — `KeyFrameAnimation<T>` (the bottom of a property's expression chain) / animators / easing; integer animators round to even, and the 32/64-bit ones compute in double and saturate, with `Int64` / `UInt64` returning the endpoints directly (see `cd6c40b5b`)
- `Audio/` — sample-rate-agnostic audio graph
- `Composition/` — per-frame composition (`ICompositor`, `CompositionContext`)
- `Engine/` — `EngineObject`, `AnimatableProperty<T>`, the `Property` factory, the concrete expressions and resource reconciliation. `IProperty`, `IExpressionProperty`, `SimpleProperty`, `ValueOnlyProperty`, `ListProperty` and the expression interfaces live in Beutl.Core (namespace `Beutl`).
- `Media/Proxy/` — MIT-side proxy metadata, resolver, queue, eviction, and value types. Concrete FFmpeg generation stays outside Engine.
- `Media/Html/` and `Graphics/HtmlClip.cs` — the HTML clip: a drawable that asks an `IHtmlPageProvider` (`DecoderRegistry.HtmlPages`) for a page's pixels at the clip's own time. The engine knows no browser: `Beutl.Html` implements the provider with CEF in a worker, and a host without one gets a clip that draws nothing and says why in `HtmlClip.RenderError`. `HtmlFrameService` keeps the open pages and the frames, shared by the clips of one provider; a failed page is dropped there so the next frame opens it again. A page that draws but complains (a `seek` that throws, an error written to the console) hands what it reported over with the frame (`HtmlFrame.Warnings`), which stays with the frame in the cache; the clip keeps it in `HtmlClip.RenderWarnings`, and a page that reported something at a time is drawn at that time and never taken for the frame before.

## Mandatory rules in this subtree

1. **No UI references.** `using Avalonia.*` or any `Beutl.Editor*` / `Beutl.Controls*` symbol here is a build break. The project file enforces this via `ProjectReference` shape; do not loosen it.
2. **Source generators run from `Beutl.Engine.SourceGenerators`** as an analyzer reference. Changes that touch generated APIs (e.g. the generated `Resource` classes) must be exercised by `tests/SourceGeneratorTest/` and `tests/Beutl.UnitTests/` together — coverage on one side is not enough.
3. **`InternalsVisibleTo`** grants are declared in `Properties/AssemblyInfo.cs`. Do not add more without a discussion.
4. **`FilterEffect` / `Drawable` authoring** must follow the [resolution-independent rendering guide](../../docs/extension-authoring/resolution-independent-rendering.md) whenever scale, intermediate buffers, brushes, or shaders are involved.
5. **Avoid allocations on the render hot path.** Prefer `stackalloc` / pooled arrays in render-node `Process(...)` and request-execution paths. Profile before optimising past that.
6. **Proxy media stays on the MIT side.** `Media/Proxy/` may expose Engine abstractions such as `IProxyGenerator`, but it must not reference `Beutl.Extensions.FFmpeg`, `Beutl.FFmpegWorker`, or FFmpeg IPC implementation types.

## Common traps

- **C# scripts run synchronously.** `CSharpScriptEffect`, property `StringExpression<T>`, and the node
  graph's `ExpressionNode` use `SynchronousScriptCompiler` before creating a runner. It rejects `await`,
  `await using`, and `await foreach`, including awaits in nested methods and lambdas, with a compilation
  error. These hosts access frame-owned state and synchronously wait for the runner, so an asynchronous
  continuation can deadlock the render dispatcher or outlive the frame. Keep computations synchronous.

- **Integer animator overflow** — interpolating `int` / `long` between distant keyframes can overflow. Compute in double and saturate, returning the endpoints directly for `long` / `ulong`; see `cd6c40b5b` for the regression test pattern.
- **Render-node invalidation** — when state affecting `Process(...)` output changes, call `MarkChanged()` so a cached render output is not served for stale state.
- **`GeometryShape` placement is not origin-normalized** — `Shape.OnDraw` draws the path at its own coordinates while alignment centers a box of `geometry.Bounds.Size`, so the drawn center = alignment-resolved center + `geometry.Bounds.Position` (deliberately kept; characterized by `GeometryShapePlacementTests` in Beutl.AgentToolkit.Tests). Paths must be authored with bounds starting at `(0,0)`; the GUI path editor and player overlay mirror this model (`PathEditorViewModel.CalculateMatrix`, `PlayerView.axaml.MouseControl.cs`).
