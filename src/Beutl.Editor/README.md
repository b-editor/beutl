# Beutl.Editor contributor guide

This subtree is the **non-UI editor logic** — undo / redo, project packaging, virtualised project root, history transactions. It ships in the extension SDK, so a public type here is public API. The Avalonia views live in `Beutl.Editor.Components` and `Beutl/`; do **not** add `using Avalonia.*` here. [Where new code goes](../../CONTRIBUTING.md#where-new-code-goes) says which of the three a change belongs to.

## What lives here

- `HistoryManager.cs` / `HistoryTransaction.cs` / `HistoryEntry.cs` — undo / redo stack
- `EditSession.cs` — `HistoryManager.BeginEdit` opens one session at a time; a gesture's changes made inside `Enter()` become one entry. Other writers (agent edits, added elements, restores) go through `RunAfterEditAsync` and run after the session closes
- `Operations/` — `ChangeOperation` commands that history records
- `OperationSequenceGenerator.cs` — monotonically increasing sequence numbers for recorded operations
- `AutoSaveService.cs` — saves after each history commit; called on the UI thread
- `ProjectPackageService.cs` / `ResourceRelocationService.cs` — `.beutl` package import / export, asset relocation
- `Observers/` — turn model changes into `ChangeOperation`s for history
- `VirtualProjectRoot.cs` — in-memory project root used by tests and packaging
- `Services/I*Service.cs` — **editing pipeline** consumed by the Timeline View and ViewModel. The View calls a service instead of writing `Scene` properties and calling `history.Commit` itself. Services own the single-commit boundary per user-visible operation.

## Editing services

Located under `Services/`:

- `ISceneTimeRangeService` — Scene Start / Duration edits. `SetStart` / `SetEnd` are one-shot mutate+commit for keyboard / menu callers. The ruler drags call `UpdateStartDrag` / `UpdateEndDrag` per pointer frame inside a `DragSession`, whose edit session commits one entry and reverts on Escape or Undo.
- `IElementMoveService` — single / multi-element move + Alt+drag duplicate. `Move(...)` returns `Moved` / `None`; `DuplicateOrMove(...)` returns `Duplicated`, `FellBackToMove`, or `DuplicateOverlapsSource` and falls back to a plain move when the duplicate cannot be staged.
- `IElementResizeService` — `Resize(scene, IReadOnlyList<ElementResizeRequest>)` writes the final sizes (per element: start, length, zIndex) in one transaction. The View handles per-frame preview via VM reactive properties; the service is invoked once on drag release.
- `IElementClipboardService` — Copy / Cut / Paste. Dispatches on `IClipboardGateway` formats (`Elements`, `Element`, `Files`, `Bitmap`) so `Beutl.Editor` stays Avalonia-free.
- `IElementDuplicateService` — selection duplicate + Alt+drag position duplicate. Wraps the existing `DuplicateHelper`; `DuplicateAtClickedPosition` runs a bounded spiral search (`<= 100_000` steps) so a packed timeline cannot hang the caller.
- `IElementStructureService` — Delete / Split, and Group / Ungroup for the links in `Scene.Groups`. Structural ops that mutate `Scene.Children` / `Scene.Groups`; the scene's next save writes or deletes the element files.
- `IElementGroupService` (internal) — makes groups that hold elements (`GroupElement`: a portal with an object behind it), takes them apart, and puts elements into one. The rows a group holds are its portal's `Count`; every service that moves, adds or removes elements wraps the edit in a `GroupBoxKeeper`, which keeps the box around its content.
- `IElementAlignmentService` (internal) — lines the selected elements up in time (`ElementAlignment`: starts, ends, the playhead, one after another) in one commit. What is linked with an element, or in a group, moves with it, and nothing lands on another element.
- `SceneCollectionService` (internal) — makes one placed scene of several elements, with the texts in it as scene inputs when that is asked for, and puts the elements of a placed scene back onto the timeline. The new scene and its files come and go with the step in the history, through `IProjectScenes`, which the app's editor implements.
- `FreezeFrameService` (internal) — lets the picture of a video stand still from a time on: `Insert` puts a still in between and moves back all that comes later, `FreezeToEnd` stops the rest of the element. The still is the same video at a speed of 0%, with its keyframes held at their values of that moment.
- `VolumeLevels` (internal) — measures how loud elements are by themselves and brings them to one loudness by their volumes in one command; all cuts of one recording get the same change, and what would go above 0 dB gets a limiter.
- `IElementAttributeService` — SetEnabled / SetAccentColor. Single-element property writes; no file I/O. Split from structure service so a plugin replacing one does not inherit the other.
- `IElementNudgeService` — debounced keyboard nudge. The nudge window is an edit session, so a nudge never lands in another feature's entry. `System.Threading.Timer` (not `DispatcherTimer`) keeps it Avalonia-free; `Flush` is wired to `HistoryManager.BeforeMutation` inside `EditViewModel`, so Undo / Redo and the start of another session complete it first.
- `ILayerMoveService` — `ApplyMove(scene, oldLayer, newLayer, directElements)` owns the `Element.ZIndex` writes for the direct and shifted sets and commits one `MoveLayer` entry. Returns a `LayerMovePlan` listing the affected elements; the caller (LayerHeader View) drives matching animations afterward.
- `IClipboardGateway` + `ClipboardEntry` + `BeutlClipboardFormats` — Avalonia-free clipboard abstraction. The concrete `AvaloniaClipboardGateway` lives in `Beutl.Editor.Components/Services/`.

Add new edit-pipeline services here, not in `Beutl.Editor.Components`. The View / ViewModel must reach them through `IEditorContext.GetRequiredService<...>`.

## Mandatory rules

1. **Every undoable model mutation is recorded by the observers (or `Record`) and committed by its owner.** A gesture writes inside `Enter()` of the session `BeginEdit` opened and ends it with `Complete` or `Cancel`; a one-shot edit commits with `Commit` or `ExecuteInTransaction`. Other writers go through `RunAfterEditAsync` and run once the session closes.
2. **State derived from values is recomputed, not recorded.** The `TimeRange` and `ZIndex` that engine objects get from their element and `Connection.Status` are `[NotTracked]`, and an input port writes its connection-driven expression inside the internal `HistoryReplay` scope.
3. **Children with IDs are recorded in the same transaction as the change that creates them.** Model3D meshes, equalizer bands and GroupNode mirror ports are created by their owner's change handler, which skips rebuilding them while `HistoryReplay.IsActive`, because replay restores the recorded children.
4. **No Avalonia / view types here.** ViewModels live in `Beutl.Editor.Components`, or in the app when only the app uses them; this project is consumed by them, not the other way around.
   The exception is `PropertyEditors/`: the Avalonia-free bases of the property editor view models, which extensions derive from.
5. **`AutoSaveService` runs on the UI thread.** The editor calls it through the dispatcher after each history commit.

## Background work that reads the document

The UI thread writes the model. Work off that thread reads it in one of these ways:

- **Display work that is redone after an edit** (thumbnails, waveforms) may read the live model through Reconcile, from an engine thread or the pool. If it fails, drop the result; the next request rebuilds it.
- **Analysis whose result the user keeps** (BPM, cuts, silence) copies the values, or a `SceneSnapshot`, on the UI thread first. Only for a scene that cannot be copied does it compose on the owning thread, one window at a time, and it drops a result that `Scene.Edited` has made stale. `Services/ElementAudioComposition.cs` does this for audio.
- **Saving** writes on workers and rewrites on the UI thread whatever was touched meanwhile.

State that background work publishes arrives on the thread that wrote it; the receiver moves it to the UI thread.

## Tests

Unit tests for this subtree live in `tests/Beutl.UnitTests/Editor*/` (NUnit). Add matching coverage whenever a new operation or service is introduced.
