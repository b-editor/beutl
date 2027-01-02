using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Services.Captions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

internal sealed class ElementClipboardService : IElementClipboardService
{
    private static readonly ILogger s_logger = Log.CreateLogger<ElementClipboardService>();

    private readonly HistoryManager _historyManager;
    private readonly EditorConfig _configuration;
    private readonly IClipboardGateway _clipboard;
    private readonly IElementDuplicateService _duplicateService;
    private readonly SceneFileImporter? _fileImporter;
    private readonly Func<IReadOnlyList<CaptionTemplate>, Task<CaptionTemplate?>>? _chooseCaptionTemplate;
    private readonly Func<Color> _imageAccentColorFactory;
    private readonly IEditorContext? _editor;
    private readonly CopiedElement? _copied;

    /// <param name="imageAccentColorFactory">Accent color for an element created
    /// from a bitmap paste. Production passes <c>ElementAccentColorGenerator.GenerateColor</c>;
    /// tests can pass a fixed color.</param>
    internal ElementClipboardService(
        HistoryManager historyManager, EditorConfig configuration,
        IClipboardGateway clipboard,
        IElementDuplicateService duplicateService,
        Func<Color> imageAccentColorFactory,
        SceneFileImporter? fileImporter,
        Func<IReadOnlyList<CaptionTemplate>, Task<CaptionTemplate?>>? chooseCaptionTemplate,
        IEditorContext? editor = null,
        CopiedElement? copied = null)
    {
        _configuration = configuration;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _duplicateService = duplicateService ?? throw new ArgumentNullException(nameof(duplicateService));
        _imageAccentColorFactory = imageAccentColorFactory ?? throw new ArgumentNullException(nameof(imageAccentColorFactory));
        _fileImporter = fileImporter;
        _chooseCaptionTemplate = chooseCaptionTemplate;
        _editor = editor;
        _copied = copied;
    }

    // Asked after the last await before a change: the editor can be suspended while the clipboard is read.
    private bool IsEditorSuspended => _editor is { IsEnabled.Value: false };

    public async Task<bool> CopyAsync(IReadOnlyList<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Count == 0) return false;

        var entries = new List<ClipboardEntry>(3);
        string singleJson = CoreSerializer.SerializeToJsonString(elements[0]);
        entries.Add(new(BeutlClipboardFormats.Element, singleJson));
        entries.Add(new(BeutlClipboardFormats.Text, singleJson));

        if (elements.Count > 1)
        {
            JsonNode multiNode = new JsonArray(
                elements.Select(JsonNode (e) => CoreSerializer.SerializeToJsonObject(e)).ToArray());
            entries.Add(new ClipboardEntry(BeutlClipboardFormats.Elements, multiNode.ToJsonString()));
            // A cut takes the clips out of their groups in the scene, and another scene never had them.
            entries.Add(new ClipboardEntry(BeutlClipboardFormats.ElementGroups, SerializeGroups(elements)));
        }

        if (!await _clipboard.SetAsync(entries)) return false;

        _copied?.Set(singleJson);
        return true;
    }

    // The groups as far as the copied clips reach.
    private static string SerializeGroups(IReadOnlyList<Element> elements)
    {
        List<ImmutableHashSet<Guid>> groups = elements[0].FindHierarchicalParent<Scene>() is { } scene
            ? DuplicateHelper.MapGroups(scene.Groups, elements, elements)
            : [];
        return JsonSerializer.Serialize(groups);
    }

    // Null when the clipboard has no groups that can be read, which leaves the groups of the scene to go by.
    private static List<ImmutableHashSet<Guid>>? ParseGroups(string? json)
    {
        if (json is null) return null;

        try
        {
            List<ImmutableHashSet<Guid>>? groups = JsonSerializer.Deserialize<List<ImmutableHashSet<Guid>>>(json);
            return groups is null || groups.Contains(null!) ? null : groups;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool> CutAsync(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        Element[] editable = elements.Where(e => !scene.IsElementLocked(e)).ToArray();
        if (editable.Length == 0) return false;

        // Abort the delete half if the clipboard write failed, else the user
        // loses the elements with no way to paste them back.
        if (!await CopyAsync(editable))
        {
            s_logger.LogWarning(
                "CutAsync aborted: clipboard unavailable, preserving {Count} element(s).",
                editable.Length);
            return false;
        }

        // A lock applied to a clip or its layer during the awaited clipboard write must still be
        // honored: re-filter before removal so a now-locked clip is not deleted (it stays copyable).
        editable = editable.Where(e => !scene.IsElementLocked(e)).ToArray();
        if (editable.Length == 0) return true;

        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, editable);
        RippleHelper.RemoveAndShiftAfter(scene, editable, ripple, scene.RemoveChild);
        boxes?.Apply();

        scene.RemoveElementsFromGroups(editable.Select(e => e.Id.Value).ToArray());

        _historyManager.Commit(CommandNames.CutElement);
        return true;
    }

    public Task<ElementPasteOutcome> PasteAsync(Scene scene, MediaTime clickedFrame, int clickedLayer)
        => PasteCoreAsync(scene, clickedFrame, clickedLayer, skipsLocks: false);

    public Task<ElementPasteOutcome> PasteSkippingLocksAsync(Scene scene, MediaTime start, int layer)
        => PasteCoreAsync(scene, start, layer, skipsLocks: true);

    private async Task<ElementPasteOutcome> PasteCoreAsync(Scene scene, MediaTime clickedFrame, int clickedLayer, bool skipsLocks)
    {
        ArgumentNullException.ThrowIfNull(scene);

        IReadOnlyList<string> formats = await _clipboard.GetFormatsAsync();

        if (formats.Contains(BeutlClipboardFormats.Elements))
        {
            return await PasteElementsAsync(scene, clickedFrame, clickedLayer);
        }

        if (formats.Contains(BeutlClipboardFormats.Element))
        {
            return await PasteSingleElementAsync(scene, clickedFrame, clickedLayer);
        }

        if (formats.Contains(BeutlClipboardFormats.Files))
        {
            return await PasteFilesAsync(scene, clickedFrame, clickedLayer, skipsLocks);
        }

        if (formats.Contains(BeutlClipboardFormats.Bitmap))
        {
            return await PasteBitmapAsync(scene, clickedFrame, clickedLayer);
        }

        return ElementPasteOutcome.Empty;
    }

    private static ElementPasteOutcome Refused(ElementAddFailure failure) => new(false, default, 0, failure);

    private async Task<ElementPasteOutcome> PasteElementsAsync(Scene scene, MediaTime clickedFrame, int clickedLayer)
    {
        if (scene.Uri is null)
        {
            s_logger.LogWarning("PasteElementsAsync skipped: scene has no Uri.");
            return Refused(new ElementSceneNotSavedFailure());
        }

        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteElementsAsync skipped: layer {Layer} is locked.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        string? json = await _clipboard.TryGetStringAsync(BeutlClipboardFormats.Elements);
        if (json is null) return ElementPasteOutcome.Empty;
        if (ClipboardJson.TryParse(json) is not JsonArray array || array.Count == 0)
        {
            return ElementPasteOutcome.Empty;
        }

        List<ImmutableHashSet<Guid>>? groups =
            ParseGroups(await _clipboard.TryGetStringAsync(BeutlClipboardFormats.ElementGroups));

        // Re-check after the awaited clipboard read: the layer may have been locked during the await.
        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteElementsAsync skipped: layer {Layer} was locked during paste.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        var oldElements = new Element[array.Count];
        for (int i = 0; i < array.Count; i++)
        {
            var element = new Element();
            CoreSerializer.PopulateFromJsonObject(element, array[i]!.AsObject());
            oldElements[i] = element;
        }

        if (IsEditorSuspended) return Refused(new ElementEditorSuspendedFailure());

        DuplicateOutcome outcome =
            _duplicateService.DuplicateAtClickedPosition(scene, oldElements, clickedFrame, clickedLayer, groups);

        if (!outcome.Success)
        {
            // Log like the single-element / bitmap paths so a refused
            // multi-element paste is diagnosable (no free slot, staging I/O).
            s_logger.LogWarning(
                "PasteElementsAsync skipped: DuplicateAtClickedPosition failed for {Count} element(s) at ({Frame}, layer {Layer}).",
                oldElements.Length, clickedFrame, clickedLayer);
            return Refused(new InvalidElementMaterializationFailure("The pasted elements could not be duplicated."));
        }

        return new ElementPasteOutcome(
            Pasted: true,
            ScrollTo: outcome.ScrollToRange,
            ScrollToZIndex: outcome.ScrollToZIndex,
            AddFailure: null);
    }

    private async Task<ElementPasteOutcome> PasteSingleElementAsync(Scene scene, MediaTime clickedFrame, int clickedLayer)
    {
        if (scene.Uri is null)
        {
            s_logger.LogWarning("PasteSingleElementAsync skipped: scene has no Uri.");
            return Refused(new ElementSceneNotSavedFailure());
        }

        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteSingleElementAsync skipped: layer {Layer} is locked.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        string? json = await _clipboard.TryGetStringAsync(BeutlClipboardFormats.Element);
        if (json is null) return ElementPasteOutcome.Empty;
        if (ClipboardJson.TryParse(json) is not JsonObject obj) return ElementPasteOutcome.Empty;

        // Re-check after the awaited clipboard read: the layer may have been locked during the await.
        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteSingleElementAsync skipped: layer {Layer} was locked during paste.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        var oldElement = new Element();
        CoreSerializer.PopulateFromJsonObject(oldElement, obj);

        ObjectRegenerator.Regenerate(oldElement, out Element newElement);
        newElement.Start.Value = clickedFrame;
        newElement.ZIndex.Value = clickedLayer;

        return AddPastedElement(scene, newElement);
    }

    private async Task<ElementPasteOutcome> PasteFilesAsync(Scene scene, MediaTime clickedFrame, int clickedLayer, bool skipsLocks)
    {
        if (_fileImporter is null) return ElementPasteOutcome.Empty;

        IReadOnlyList<string>? files = await _clipboard.TryGetFilePathsAsync();
        if (files is null || files.Count == 0) return ElementPasteOutcome.Empty;

        SceneFileImportResult? imported = await _fileImporter.AddAsync(
            scene, files, clickedFrame, clickedLayer, chooseCaptionTemplate: _chooseCaptionTemplate,
            place: skipsLocks ? static description => description with { SkipsLockedLayers = true } : null);
        if (imported is null) return ElementPasteOutcome.Empty;
        if (!imported.AddResult.IsSuccess)
        {
            return Refused(imported.AddResult.Failure!);
        }

        Element scrollTarget = imported.FirstCaption ?? imported.AddResult.Items[^1].PrimaryElement;
        _fileImporter.ReportSkippedCues(imported.FilesWithSkippedCues);
        return new ElementPasteOutcome(
            Pasted: true,
            ScrollTo: scrollTarget.Range,
            ScrollToZIndex: scrollTarget.ZIndex.Value,
            AddFailure: null);
    }

    private async Task<ElementPasteOutcome> PasteBitmapAsync(Scene scene, MediaTime clickedFrame, int clickedLayer)
    {
        if (scene.Uri is null)
        {
            s_logger.LogWarning("PasteBitmapAsync skipped: scene has no Uri.");
            return Refused(new ElementSceneNotSavedFailure());
        }

        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteBitmapAsync skipped: layer {Layer} is locked.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        ReadOnlyMemory<byte>? png = await _clipboard.TryGetBitmapPngAsync();
        if (png is null) return ElementPasteOutcome.Empty;

        // Re-check after the awaited clipboard read: the layer may have been locked during the await.
        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteBitmapAsync skipped: layer {Layer} was locked during paste.", clickedLayer);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        if (IsEditorSuspended) return Refused(new ElementEditorSuspendedFailure());

        string dir = Path.GetDirectoryName(scene.Uri.LocalPath)!;
        string resDir = Path.Combine(dir, "resources");
        Directory.CreateDirectory(resDir);

        string imageFile = RandomFileNameGenerator.Generate(resDir, "png");
        await File.WriteAllBytesAsync(imageFile, png.Value.ToArray());

        // The file write is another await; re-check the lock before the scene mutation and delete the
        // just-written resource so a row locked during the write leaves no element and no orphan file.
        if (scene.IsLayerLocked(clickedLayer))
        {
            s_logger.LogWarning("PasteBitmapAsync skipped: layer {Layer} was locked during paste.", clickedLayer);
            DeleteOrphanResource(imageFile);
            return Refused(new LockedElementLayerFailure(clickedLayer));
        }

        ImageSource image = ImageSource.Open(imageFile);
        var sourceImage = new SourceImage
        {
            Source = { Value = image },
            FrameFit = { Value = InitialFrameFit.Of(image, scene.FrameSize.Value) },
        };
        CanonicalTransformLayout.SeedEmptyGroup(sourceImage);
        var newElement = new Element
        {
            Start = { Value = clickedFrame },
            Length = { Value = MediaTime.FromSeconds(5) },
            ZIndex = { Value = clickedLayer },
            AccentColor = { Value = _imageAccentColorFactory() },
            Name = { Value = Path.GetFileName(imageFile) },
        };
        newElement.AddObject(sourceImage);

        ElementPasteOutcome outcome = AddPastedElement(scene, newElement);
        if (!outcome.Pasted)
        {
            // The placement search did not find a usable slot, so the written image would be orphaned.
            DeleteOrphanResource(imageFile);
        }

        return outcome;
    }

    private void DeleteOrphanResource(string imageFile)
    {
        try
        {
            File.Delete(imageFile);
        }
        catch (Exception ex)
        {
            // Best-effort cleanup: a failed delete must not turn the graceful refusal into a throw.
            s_logger.LogWarning(ex, "PasteBitmapAsync: failed to delete orphaned resource {File}.", imageFile);
        }
    }

    // The element's file is written when the scene is next saved.
    private ElementPasteOutcome AddPastedElement(Scene scene, Element newElement)
    {
        if (IsEditorSuspended) return Refused(new ElementEditorSuspendedFailure());

        // AddChild's default Auto handling would slide the clip into the next gap and shorten it.
        // Paste instead searches for a free slot like duplicate, keeping the clip length and using
        // the clicked start as the anchor.
        var rowOffsets = new HashSet<int> { 0 };
        HashSet<int> lockedRows = ElementPlacementHelper.GetLockedRows(scene);
        var anchor = ElementPlacementHelper.FindFreeAnchor(
            scene,
            newElement.Range,
            rowOffsets,
            lockedRows,
            newElement.Start.Value,
            newElement.ZIndex.Value);
        if (anchor is null)
        {
            s_logger.LogWarning("AddPastedElement skipped: free-slot search was exhausted.");
            return Refused(new InvalidElementMaterializationFailure("No free slot was found for the pasted element."));
        }

        (MediaTime start, int zIndex) = anchor.Value;

        // The search only returns unlocked destinations; keep the guard at the
        // insertion boundary so placement never depends on that invariant alone.
        if (ElementPlacementHelper.AnyDestinationRowLocked(zIndex, rowOffsets, lockedRows))
        {
            s_logger.LogWarning(
                "AddPastedElement skipped: free-slot search returned a locked layer {Layer}.", zIndex);
            return Refused(new LockedElementLayerFailure(zIndex));
        }

        newElement.Start.Value = start;
        newElement.KeepStartOnJoining();
        newElement.ZIndex.Value = zIndex;
        newElement.Uri = ElementFileNaming.GetUri(scene.Uri!, newElement.Id.Value);
        scene.AddChild(newElement, ElementOverlapHandling.Allow, _configuration.AutoAdjustSceneDuration.Value);
        _historyManager.Commit(CommandNames.PasteElement);

        return new ElementPasteOutcome(
            Pasted: true,
            ScrollTo: newElement.Range,
            ScrollToZIndex: newElement.ZIndex.Value,
            AddFailure: null);
    }
}
