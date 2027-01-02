using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

internal sealed partial class ElementAdderImpl : IElementAdder, IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ElementAdderImpl>();
    private readonly EditViewModel _context;
    private readonly ElementSourceHandlerRegistry _sourceHandlers;
    private readonly AsyncOperationLifetime _operations = new();

    // Set only by tests: runs after an imported video's element is created and before its audio opens, so a
    // test can make that step fail.
    internal Action? BeforeCompanionAudioMaterialization { get; set; }

    // Set only by tests: runs just before the history transaction that adds the elements, so a test can
    // cancel at that point.
    internal Action? BeforeHistoryTransaction { get; set; }

    public ElementAdderImpl(EditViewModel context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _sourceHandlers = new ElementSourceHandlerRegistry(
        [
            new ElementSourceHandlerRegistration(new EngineObjectSourceHandler()),
            new ElementSourceHandlerRegistration(new ElementTemplateSourceHandler()),
            new ElementSourceHandlerRegistration(new ElementSetTemplateSourceHandler()),
            new ElementSourceHandlerRegistration(new FileSourceHandler(this)),
        ],
        context.ExtensionProvider,
        failure => _logger.LogWarning(
            failure.Exception,
            "Ignoring invalid element source-handler contribution from {ExtensionType}.",
            failure.ExtensionType));
    }

    internal bool HasFileSourceOverride()
    {
        if (!_sourceHandlers.TryAcquire(typeof(ElementSource.File), out var lease))
            return false;

        using (lease)
        {
            return lease.Handler is not FileSourceHandler;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _operations.DisposeAsync();
        await _sourceHandlers.DisposeAsync();
    }

    public ValueTask<ElementAddResult> AddAsync(
        IReadOnlyList<ElementDescription> descriptions,
        CancellationToken cancellationToken)
        => AddAsync(descriptions, cancellationToken, runCommit: null, captureValidation: null);

    internal async ValueTask<ElementAddResult> AddAsync(
        IReadOnlyList<ElementDescription> descriptions,
        CancellationToken cancellationToken,
        Func<Func<ElementAddResult>, CancellationToken, ValueTask<ElementAddResult>>? runCommit,
        Func<Scene, Action?>? captureValidation)
    {
        using AsyncOperationLifetime.Operation operation = _operations.TryEnter()
            ?? throw new ObjectDisposedException(nameof(ElementAdderImpl));
        using CancellationTokenSource linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            operation.CancellationToken);
        CancellationToken operationToken = linkedCancellation.Token;
        var handlerLeases = new List<IElementSourceHandlerLease>();
        var preflightLeases = new List<IElementSourcePreflight>();
        var materializationResources = new List<ElementMaterializationResource>();
        ElementAddResult? result = null;
        try
        {
            result = await AddCoreAsync(
                descriptions,
                handlerLeases,
                preflightLeases,
                materializationResources,
                runCommit,
                captureValidation,
                operationToken);
            return result;
        }
        finally
        {
            try
            {
                await ReleasePipelineResourcesAsync(preflightLeases, materializationResources);
            }
            finally
            {
                ReleaseHandlerLeases(handlerLeases);
            }
        }
    }

    private async ValueTask<ElementAddResult> AddCoreAsync(
        IReadOnlyList<ElementDescription> descriptions,
        ICollection<IElementSourceHandlerLease> handlerLeases,
        ICollection<IElementSourcePreflight> preflightLeases,
        ICollection<ElementMaterializationResource> materializationResources,
        Func<Func<ElementAddResult>, CancellationToken, ValueTask<ElementAddResult>>? runCommit,
        Func<Scene, Action?>? captureValidation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        cancellationToken.ThrowIfCancellationRequested();
        if (descriptions.Count == 0)
            return ElementAddResult.Failed(new EmptyElementAddRequestFailure());

        _logger.LogInformation("Adding {Count} new element descriptions.", descriptions.Count);
        Scene scene = _context.Scene;
        Guid sceneId = scene.Id.Value;
        var plans = new List<ElementCreationPlan>(descriptions.Count);
        ElementAddResult? preflightFailure = await PreflightAsync(
            scene, descriptions, plans, handlerLeases, preflightLeases, cancellationToken);
        if (preflightFailure is not null)
            return preflightFailure;

        var itemResults = new List<ElementAddItemResult>(descriptions.Count);
        var groups = new List<ImmutableHashSet<Guid>>();
        var materializations = new List<ElementMaterialization>(descriptions.Count);
        ElementAddResult? materializationFailure = await MaterializeAsync(
            scene,
            plans,
            itemResults,
            groups,
            materializations,
            materializationResources,
            cancellationToken);
        if (materializationFailure is not null)
            return materializationFailure;

        ElementAddResult Commit() => CommitBatch(
            scene, sceneId, plans, itemResults, groups, materializations, captureValidation, cancellationToken);

        if (runCommit is not null)
            return await runCommit(Commit, cancellationToken);

        // A batch prepared while an edit session is open is added after the session ends.
        ElementAddResult? result = null;
        await _context.HistoryManager.RunAfterEditAsync(() => result = Commit(), cancellationToken);

        return result!;
    }

    // Acquires a handler and a preflight for every description; returns the failure that rejects the batch.
    private async ValueTask<ElementAddResult?> PreflightAsync(
        Scene scene,
        IReadOnlyList<ElementDescription> descriptions,
        List<ElementCreationPlan> plans,
        ICollection<IElementSourceHandlerLease> handlerLeases,
        ICollection<IElementSourcePreflight> preflightLeases,
        CancellationToken cancellationToken)
    {
        foreach (ElementDescription description in descriptions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_sourceHandlers.TryAcquire(
                    description.Source.GetType(),
                    out IElementSourceHandlerLease? handlerLease))
            {
                return ElementAddResult.Failed(
                    new UnsupportedElementSourceFailure(description.Source.GetType()));
            }
            handlerLeases.Add(handlerLease);
            IElementSourceHandler handler = handlerLease.Handler;

            ElementSourcePreflightResult preflight;
            try
            {
                preflight = await handler.PreflightAsync(
                    new ElementSourcePreflightContext(scene, description),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure(
                        $"Preflight failed for element source '{description.Source.GetType().FullName}'.",
                        ex));
            }

            if (preflight is null)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure("The element source handler returned no preflight result."));
            }
            if (!preflight.IsSuccess)
                return ElementAddResult.Failed(preflight.Failure!);
            if (preflight.Preflight is null || preflight.TargetLayers.Count == 0)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure("The element source handler returned an incomplete preflight result."));
            }
            preflightLeases.Add(preflight.Preflight);

            if (FindLockedTargetLayer(scene, description, preflight.TargetLayers) is { } lockedLayer)
            {
                _logger.LogInformation(
                    "Refusing element batch because target layer {Layer} is locked.",
                    lockedLayer);
                return ElementAddResult.Failed(new LockedElementLayerFailure(lockedLayer));
            }

            plans.Add(new ElementCreationPlan(
                description,
                handlerLease,
                preflight.Preflight,
                preflight.TargetLayers.ToImmutableHashSet()));
        }

        return null;
    }

    // Materializes every plan into prepared elements with their URIs; returns the failure that rejects the batch.
    private async ValueTask<ElementAddResult?> MaterializeAsync(
        Scene scene,
        List<ElementCreationPlan> plans,
        List<ElementAddItemResult> itemResults,
        List<ImmutableHashSet<Guid>> groups,
        List<ElementMaterialization> materializations,
        ICollection<ElementMaterializationResource> materializationResources,
        CancellationToken cancellationToken)
    {
        var elementReferences = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        var elementIds = _context.Scene.Children
            .Select(element => element.Id.Value)
            .ToHashSet();

        foreach (ElementCreationPlan plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementSourceMaterializationResult result;
            try
            {
                result = await plan.HandlerLease.Handler.MaterializeAsync(
                    new ElementSourceMaterializationContext(scene, plan.Description),
                    plan.Preflight,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new ElementMaterializationFailure(
                        $"Materialization failed for element source '{plan.Description.Source.GetType().FullName}'.",
                        ex));
            }

            if (result is null)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        "The element source handler returned no materialization result."));
            }
            if (!result.IsSuccess)
                return ElementAddResult.Failed(result.Failure!);
            if (result.Materialization is not { } materialization)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        "The element source handler returned an incomplete materialization result."));
            }
            foreach (ElementMaterializationResource resource in materialization.Resources)
            {
                materializationResources.Add(resource);
            }

            ElementAddFailure? validationFailure = ValidateMaterialization(
                materialization,
                plan.TargetLayers,
                elementReferences,
                elementIds);
            if (validationFailure is not null)
            {
                return ElementAddResult.Failed(validationFailure);
            }

            try
            {
                AssignElementUris(scene, materialization);
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        $"The materialized elements could not apply their request metadata: {ex.Message}"));
            }

            groups.AddRange(materialization.Groups.Select(group => group.ToImmutableHashSet()));
            materializations.Add(materialization);
            itemResults.Add(new ElementAddItemResult(
                plan.Description,
                materialization.PrimaryElement,
                materialization.CompanionElements));
        }

        return null;
    }

    // The elements take only their URIs: the next save writes their files, as it does for duplicates.
    private static void AssignElementUris(Scene scene, ElementMaterialization materialization)
    {
        foreach (Element element in materialization.Elements)
        {
            element.Uri = CreateElementUri(scene, element);
        }
    }

    // The file an element of the scene is saved to when it has none yet.
    internal static Uri CreateElementUri(Scene scene, Element element)
    {
        Uri? sceneUri = scene.Uri;
        return sceneUri is not null
            ? ElementFileNaming.GetUri(sceneUri, element.Id.Value)
            : RandomFileNameGenerator.GenerateUri(
                UnsavedSceneStorage.GetElementDirectory(scene.Id.Value),
                EditorConstants.ElementFileExtension);
    }

    private ElementAddResult CommitBatch(
        Scene scene,
        Guid sceneId,
        List<ElementCreationPlan> plans,
        List<ElementAddItemResult> itemResults,
        List<ImmutableHashSet<Guid>> groups,
        List<ElementMaterialization> materializations,
        Func<Scene, Action?>? captureValidation,
        CancellationToken cancellationToken)
    {
        CommitValidationFailure? commitValidation = RevalidateBeforeCommit(
            scene,
            sceneId,
            plans,
            itemResults);
        if (commitValidation is not null)
        {
            return ElementAddResult.Failed(commitValidation.Failure);
        }

        CommitValidationFailure? gatedCommitValidation = null;
        try
        {
            BeforeHistoryTransaction?.Invoke();
            _context.HistoryManager.ExecuteInTransaction(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                gatedCommitValidation = RevalidateBeforeCommit(
                    scene,
                    sceneId,
                    plans,
                    itemResults);
                if (gatedCommitValidation is not null)
                    return;

                Action? validate = captureValidation?.Invoke(scene);
                Element[] joining = [.. itemResults.Where((_, i) => plans[i].Description.JoinsGroups).SelectMany(item => item.Elements)];
                GroupBoxKeeper? boxes = joining.Length > 0 ? GroupBoxKeeper.Capture(scene, joining) : null;
                var layerEnds = new Dictionary<(int Layer, bool StacksAboveScene), MediaTime>();
                int? firstFreeLayer = null;
                int? audioLayerDelta = null;
                for (int index = 0; index < itemResults.Count; index++)
                {
                    IReadOnlyList<Element> elements = itemResults[index].Elements;
                    ElementDescription description = plans[index].Description;
                    ElementMaterialization materialization = materializations[index];
                    var row = (description.Layer, description.StacksAboveScene);
                    if (description.FollowsPrevious && layerEnds.TryGetValue(row, out MediaTime end))
                    {
                        MediaTime firstStart = elements.Min(element => element.Start.Value);
                        foreach (Element element in elements)
                        {
                            element.Start.Value += end - firstStart;
                        }
                    }

                    if (description.StacksAboveScene)
                    {
                        firstFreeLayer ??= scene.GetFirstFreeLayer();
                        ElementPlacementHelper.StackAboveScene(scene, firstFreeLayer.Value, elements, materialization.KeepsArrangement);
                    }

                    if (description.Group is { } group)
                    {
                        PutIntoGroup(scene, group, elements);
                    }
                    else if (description.PlaceOnSeparateAudioTrack)
                    {
                        audioLayerDelta ??= FindFileImportAudioLayerDelta(scene, itemResults, index);
                        ElementPlacementHelper.MoveTogether(elements, MediaTime.Zero, audioLayerDelta.Value);
                    }
                    else if (description.SkipsLockedLayers && !description.StacksAboveScene)
                    {
                        int delta = ElementPlacementHelper.FindUnlockedLayerDelta(scene, elements, materialization.KeepsArrangement)
                                    ?? throw new NoUnlockedLayerException(description.Layer);
                        if (delta != 0) ElementPlacementHelper.MoveTogether(elements, MediaTime.Zero, delta);
                    }
                    else if (materialization.KeepsArrangement)
                    {
                        if (materialization.KeepsStart)
                            ElementPlacementHelper.PlaceOnFreeLayers(scene, elements);
                        else
                            ElementPlacementHelper.PlaceTogether(scene, elements);
                    }

                    foreach (Element element in elements)
                    {
                        scene.AddChild(
                            element,
                            materialization.KeepsArrangement || description.PlaceOnSeparateAudioTrack
                                ? ElementOverlapHandling.Allow
                                : ElementOverlapHandling.Auto,
                            _context.GetRequiredService<GlobalConfiguration>().EditorConfig.AutoAdjustSceneDuration.Value);
                    }

                    layerEnds[row] = elements.Max(element => element.Range.End);
                }

                boxes?.Apply();
                Element[] takingIn = [.. itemResults.Where((_, i) => plans[i].Description.TakesInNextLayer).SelectMany(item => item.Elements)];
                if (takingIn.Length > 0)
                {
                    // The groups around them grow with them.
                    GroupBoxKeeper? around = GroupBoxKeeper.Capture(scene, takingIn);
                    // From the last row up, so that a group takes in one that has its content already.
                    foreach (Element element in takingIn.OrderByDescending(element => element.ZIndex.Value))
                        GroupBoxKeeper.TakeInNextRow(scene, element);
                    around?.Apply();
                }

                if (groups.Count > 0)
                {
                    scene.Groups.AddRange(groups);
                }

                validate?.Invoke();
            }, CommandNames.AddElement, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NoUnlockedLayerException ex)
        {
            _logger.LogInformation(
                "Refusing element batch because no unlocked layer is left from layer {Layer} on.",
                ex.Layer);
            return ElementAddResult.Failed(new LockedElementLayerFailure(ex.Layer));
        }
        catch (Exception ex)
        {
            return ElementAddResult.Failed(new ElementSceneMutationFailure(ex));
        }

        if (gatedCommitValidation is not null)
        {
            return ElementAddResult.Failed(gatedCommitValidation.Failure);
        }

        ElementAddResult result = ElementAddResult.Succeeded(itemResults);
        _logger.LogInformation("Added {Count} elements successfully.", result.Elements.Count);
        return result;
    }

    private static void PutIntoGroup(Scene scene, Guid group, IReadOnlyList<Element> elements)
    {
        int first = elements.Min(element => element.ZIndex.Value);
        int rows = elements.Max(element => element.ZIndex.Value) - first + 1;
        (int Row, TimeRange Range)[] times = [.. elements.Select(element => (element.ZIndex.Value - first, element.Range))];
        if (scene.Children.FirstOrDefault(element => element.Id.Value == group) is not { } holder
            || GroupElement.Of(holder) is not { } found
            || GroupRoom.Make(scene, found, rows, times: times) is not { } row)
        {
            throw new InvalidOperationException("The group that the elements are for is gone or cannot hold them.");
        }

        ElementPlacementHelper.MoveTogether(elements, MediaTime.Zero, row - first);
    }

    private static int FindFileImportAudioLayerDelta(Scene scene, IReadOnlyList<ElementAddItemResult> items, int firstAudio)
    {
        int requestedLayer = items[firstAudio].Description.Layer;
        int lastClipLayer = items.Take(firstAudio).SelectMany(item => item.Elements).Max(element => element.ZIndex.Value);
        MediaTime start = items[firstAudio].Elements.Min(element => element.Start.Value);
        MediaTime duration = MediaTime.Zero;
        var offsets = new HashSet<int>();
        foreach (ElementAddItemResult item in items.Skip(firstAudio).TakeWhile(item => item.Description.PlaceOnSeparateAudioTrack))
        {
            (TimeRange itemRange, _, _) = DuplicateHelper.ComputePlacementRange(item.Elements);
            duration += itemRange.Duration;
            foreach (Element element in item.Elements)
            {
                offsets.Add(element.ZIndex.Value - requestedLayer);
            }
        }

        // Check the full sequence at the chosen start so later sound clips stay on the same track.
        var range = new TimeRange(start, duration);
        int layer = Math.Max(requestedLayer, checked(lastClipLayer + 1 - offsets.Min()));
        if (items[firstAudio].Description.SkipsLockedLayers)
        {
            int unlocked = ElementPlacementHelper.FindUnlockedLayer(scene, layer, offsets, range, needsRoom: true)
                           ?? throw new NoUnlockedLayerException(requestedLayer);
            return unlocked - requestedLayer;
        }

        while (offsets.Any(offset => scene.IsLayerLocked(checked(layer + offset))
                                     || scene.ElementIndex.Overlaps(checked(layer + offset), range)))
        {
            layer = checked(layer + 1);
        }

        return layer - requestedLayer;
    }

    // The first locked layer among a request's layers, which refuses it. Requests placed on free layers at commit
    // time, or whose layer nobody chose, avoid any locked destination there.
    private static int? FindLockedTargetLayer(Scene scene, ElementDescription description, IEnumerable<int> layers)
    {
        if (description.StacksAboveScene || description.PlaceOnSeparateAudioTrack || description.SkipsLockedLayers
            || description.Group is not null) return null;

        foreach (int layer in layers)
        {
            if (scene.IsLayerLocked(layer)) return layer;
        }

        return null;
    }

    private CommitValidationFailure? RevalidateBeforeCommit(
        Scene scene,
        Guid expectedSceneId,
        IReadOnlyList<ElementCreationPlan> plans,
        IReadOnlyList<ElementAddItemResult> itemResults)
    {
        // A pull, a branch switch or a save suspends the editor, and may do so while the elements are prepared.
        if (!_context.IsEnabled.Value)
        {
            return new CommitValidationFailure(new ElementEditorSuspendedFailure());
        }

        Scene currentScene = _context.Scene;
        if (!ReferenceEquals(scene, currentScene)
            || scene.Id.Value != expectedSceneId)
        {
            return new CommitValidationFailure(
                new ElementSceneChangedFailure(expectedSceneId, currentScene.Id.Value));
        }

        for (int index = 0; index < plans.Count; index++)
        {
            ElementCreationPlan plan = plans[index];
            if (FindLockedTargetLayer(scene, plan.Description, plan.TargetLayers) is { } lockedLayer)
            {
                return new CommitValidationFailure(
                    new LockedElementLayerFailure(lockedLayer));
            }

            if (itemResults[index].Elements.Any(element => !plan.TargetLayers.Contains(element.ZIndex.Value)))
            {
                return new CommitValidationFailure(
                    new InvalidElementMaterializationFailure(
                        "A materialized element changed to a layer that was not reserved during preflight."));
            }
        }

        var ids = scene.Children.Select(element => element.Id.Value).ToHashSet();
        foreach (ElementAddItemResult item in itemResults)
        {
            foreach (Element element in item.Elements)
            {
                if (!ids.Add(element.Id.Value))
                {
                    return new CommitValidationFailure(
                        new InvalidElementMaterializationFailure(
                            "Materialized element identifiers must still be unique immediately before commit."));
                }
            }
        }

        return null;
    }

    private static ElementAddFailure? ValidateMaterialization(
        ElementMaterialization materialization,
        IReadOnlySet<int> targetLayers,
        ISet<Element> knownElements,
        ISet<Guid> knownElementIds)
    {
        if (materialization.Elements.Count == 0
            || !materialization.Elements.Contains(materialization.PrimaryElement))
        {
            return new InvalidElementMaterializationFailure(
                "A materialization must contain its primary element.");
        }

        var localIds = new HashSet<Guid>();
        foreach (Element element in materialization.Elements)
        {
            if (!knownElements.Add(element))
            {
                return new InvalidElementMaterializationFailure(
                    "A materialized element instance cannot appear more than once in a batch.");
            }
            if (!localIds.Add(element.Id.Value) || !knownElementIds.Add(element.Id.Value))
            {
                return new InvalidElementMaterializationFailure(
                    "Materialized element identifiers must be unique within the scene and batch.");
            }
            if (!targetLayers.Contains(element.ZIndex.Value))
            {
                return new InvalidElementMaterializationFailure(
                    $"Materialized layer {element.ZIndex.Value} was not reserved during preflight.");
            }
        }

        foreach (IReadOnlySet<Guid> group in materialization.Groups)
        {
            if (group.Count < 2 || group.Any(id => !localIds.Contains(id)))
            {
                return new InvalidElementMaterializationFailure(
                    "Materialized groups must contain at least two elements from the same result.");
            }
        }

        return null;
    }

    private async ValueTask ReleasePipelineResourcesAsync(
        IReadOnlyList<IElementSourcePreflight> preflightLeases,
        IReadOnlyList<ElementMaterializationResource> materializationResources)
    {
        List<Exception>? errors = null;
        for (int index = materializationResources.Count - 1; index >= 0; index--)
        {
            ElementMaterializationResource resource = materializationResources[index];
            try
            {
                await resource.DisposeAsync();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        for (int index = preflightLeases.Count - 1; index >= 0; index--)
        {
            try
            {
                await preflightLeases[index].DisposeAsync();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is not null)
        {
            foreach (Exception error in errors)
            {
                _logger.LogWarning(error, "An element pipeline resource failed to release.");
            }
        }
    }

    private static void ReleaseHandlerLeases(IReadOnlyList<IElementSourceHandlerLease> handlerLeases)
    {
        for (int index = handlerLeases.Count - 1; index >= 0; index--)
        {
            handlerLeases[index].Dispose();
        }
    }

    private sealed record ElementCreationPlan(
        ElementDescription Description,
        IElementSourceHandlerLease HandlerLease,
        IElementSourcePreflight Preflight,
        IReadOnlySet<int> TargetLayers);

    private sealed record CommitValidationFailure(ElementAddFailure Failure);

    // Rolls back what earlier items of the batch added.
    private sealed class NoUnlockedLayerException(int layer) : Exception
    {
        public int Layer { get; } = layer;
    }
}
