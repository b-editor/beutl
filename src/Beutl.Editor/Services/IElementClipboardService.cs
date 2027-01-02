using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Cut / Copy / Paste pipeline for <see cref="Element"/>s. Consumes
/// <see cref="IClipboardGateway"/> so it stays unit-testable without an Avalonia
/// clipboard. <see cref="PasteAsync"/> dispatches over the four supported payloads
/// (element-list JSON, single-element JSON, files, bitmap) and commits one entry.
/// </summary>
public interface IElementClipboardService
{
    /// <summary>
    /// Publishes <paramref name="elements"/> to the platform clipboard. Returns
    /// <see langword="false"/> when the clipboard is unavailable; callers that
    /// destroy the source on a successful copy (e.g. Cut) MUST check it.
    /// </summary>
    Task<bool> CopyAsync(IReadOnlyList<Element> elements);

    Task<bool> CutAsync(Scene scene, IReadOnlyList<Element> elements, bool ripple = false);

    Task<ElementPasteOutcome> PasteAsync(Scene scene, MediaTime clickedFrame, int clickedLayer);

    // Pastes where nobody chose the layer, so pasted files move past locks over their whole length as pasted elements do.
    internal Task<ElementPasteOutcome> PasteSkippingLocksAsync(Scene scene, MediaTime start, int layer)
        => PasteAsync(scene, start, layer);
}

public sealed record ElementPasteOutcome(
    bool Pasted,
    TimeRange ScrollTo,
    int ScrollToZIndex,
    ElementAddFailure? AddFailure)
{
    public static readonly ElementPasteOutcome Empty = new(false, default, 0, null);
}
