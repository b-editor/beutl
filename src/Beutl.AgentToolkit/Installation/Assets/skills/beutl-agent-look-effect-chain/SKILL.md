---
name: beutl-agent-look-effect-chain
description: Add and edit Beutl effect chains, masks, shader properties, and node graphs of GPU passes through the Agent Editing Toolkit MCP tools. Read this before adding effects or writing a shader.
---

# Beutl Effects and Shaders

Use the requested appearance and motion to choose the edit. Beutl exposes editable building blocks, compilation diagnostics, and rendered output. It does not choose a palette, score a look, or decide that a video is finished.

## Editing contracts

Inspect the target with `read_document` and query unfamiliar properties with `get_schema(type=...)`. `list_effects(intent=...)` and `get_effect_recipe` are optional discovery aids. An absent recipe does not make a composition of geometry, masks, transforms, animation, and effects unsupported.

Patch the target through `apply_edit` with PascalCase properties and runtime `$type` discriminators. Id-keyed arrays preserve unmentioned entries. Effect order matters; inspect the existing chain before changing it. Preserve unrelated timing and media bindings. Use natural content-based names in the user's language.

When scoping effects with an `IFlowOperator` such as `DrawableGroup` or `DrawableDecorator`, prefer input through flow over directly populating its `Children`. For one source, use `Element.Objects = [source, PortalObject(Count=0, Clear=false), operator]`. For several sources, give each its own Element and place them at `ZIndex = z+1` through `z+Count`, where `z` is the operator Element's `ZIndex`, and keep a `PortalObject` immediately before the operator. Ordinary effect/transform collections such as `FilterEffectGroup.Children` still use direct children.

Groups consume all compatible upstream inputs, including an earlier background. When applying an effect to only a subset, give its input/operator chain its own Element and keep unrelated content in separate Elements outside the portal span, preserving timing and draw order.

For effects such as additive bloom, inspect the source location first. For a direct `Element.Objects` drawable, use `duplicate_object(wrapInGroup:false)` and feed the original and copy into the group through one of those arrangements. For a drawable already nested in `DrawableGroup.Children`, use `wrapInGroup:true` to append the copy to its existing group; the false path searches only direct objects. Preserve the group hierarchy and apply the recipe's drawable patch at the copy's actual nested `Children` path from `read_document`, using the returned copy ID. `LayerEffect` on a group flattens its content before group opacity, avoiding overlapping inputs showing through one another during a group fade.

A track matte is set on the Element that receives it, through `MatteMode` and `MatteSourceKind`. `MatteSourceZIndex` names the source row and is read only when `MatteSourceKind` is `Layer`. Set `IsVisibleInOutput:false` on an Element that should only supply the matte, and see `get_schema(type: "Element")` for the values. Other mattes use drawable blend/compositing behavior; there is no generic `Mask` property. `Clipping` provides an animatable rectangular crop. Scope compositing with a group/decorator and verify its actual rendered bounds. `measure_object_bounds` measures direct `Element.Objects`; nested drawables require measuring their containing group or an isolated probe.

## Shader contracts

SKSL shaders run in linear, premultiplied-alpha space, and the sRGB encode happens after the effect, so an sRGB constant pasted in reads far too bright: convert it first with the sRGB transfer function. `pow(c, 2.2)` is close only above the darkest values, where it comes out too dark. `time` and `duration` are in seconds and `progress` runs from 0 to 1, all measured over the Element's own time range.

Honor explicit language and implementation constraints. Built-in effects and declarative shaders can be combined directly. GLSL with several passes, inputs or intermediate images is a node graph: add a `NodeGraphFilterEffect` with `apply_edit`, then build its graph with `edit_node_graph`, from an effect input through shader pass nodes to a graph output, with no C# and no `CustomEffect`. `get_node_graph_guide` holds the contract and minimal examples, `list_node_types` the nodes, and `read_node_graph` the ports a pass's code declares and fresh diagnostics. `edit_node_graph` refuses an operation that cannot apply, and an edit that brings an error the graph did not have, such as code that does not compile (with the compiler's stage and line) or a wire that does not connect; errors the graph already had are reported, not refused, so read the diagnostics, and draft with `validateOnly: true`. Beutl source code is not required; use the runtime's guide, examples and schemas instead of guessing internal APIs.

`CSharpScriptEffect` with `Context.CustomEffect` remains a low-level route when C# is permitted. There, `CreateGlslShader(fragmentSource, inputCount)` and `shader.Render(execution, inputs, outputBounds, pushConstants)` run inside `Context.CustomEffect`. Dispose shader wrappers with `using`; compiled programs are cached by the effect. Inputs bind as `sampler2D` at set 0, bindings 0 through `inputCount-1`; `GLSLShader.MaximumInputCount` is the active device limit. `fragCoord` spans the output texture. Map padded or differently sized inputs using their `RasterBounds` and `Scale`; the destination-callback overload supplies the actual allocated size and density.

Push constants must match GLSL layout, occupy a multiple of 4 bytes, and fit in 128 bytes. The caller owns returned targets: dispose intermediates, return the final target through `execution.ForEach`, and dispose an empty preview result while retaining its source. Keep time-varying values in constants and derive animation from `Time` so seeking does not depend on playback order.

`validate_shader` checks the compilation of script effects, and `edit_node_graph` that of a graph's passes. Validate embedded GLSL separately from a C# wrapper: C# compilation alone does not compile GLSL. Render the relevant frames or motion with `render_still`, `render_storyboard`, or `export_video` to assess the effect itself. A successful compile or nonzero pixel difference is not evidence that the requested look has been achieved.

## Building an effect as an extension

When the user asks for an effect, drawable or tool as an extension, or wants one that these routes cannot express, write it as a Beutl extension and try it in the open editor. The `reload_extension` tool description gives the project setup; build with `dotnet build` and call `reload_extension` after each build, which keeps the project open and brings the scene's objects back as the new build. Use its types in `apply_edit` as `[AssemblyName]Namespace:Type`, or `[AssemblyName]:Type` when the namespace is the assembly name, and check them with `render_still` like any built-in. The guides at https://docs.beutl.beditor.net/extensions/implement-effect and the pages beside it describe the effect and drawable APIs. When the user wants to publish it, pack it with `dotnet pack` and call `publish_extension`, which publishes it with the account signed in to Beutl and creates the project, hidden, when it is new. Fill its listing with `update_store_project`, with screenshots rendered by `render_still`, and set `public: true` there once the user wants it listed. Publish each version once: when the extension's repository already pushes its releases to the Store from CI, do not also call `publish_extension` for that version.
