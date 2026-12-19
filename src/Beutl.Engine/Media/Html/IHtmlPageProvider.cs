namespace Beutl.Media.Html;

/// <summary>
/// Draws web pages for <see cref="Graphics.HtmlClip"/>. A host that can run a browser registers one in the
/// <see cref="Decoding.DecoderRegistry"/>; the engine only asks it for pixels.
/// </summary>
/// <remarks>
/// A page follows the HyperFrames contract: <c>window.__hf.duration</c> and <c>window.__hf.seek(t)</c>. The provider
/// owns the browser, so everything here may take as long as starting one does and may throw
/// <see cref="HtmlPageException"/>, which the engine reports on the clip and recovers from by asking again.
/// </remarks>
public interface IHtmlPageProvider
{
    /// <summary>Opens the page of <paramref name="request"/> and waits until it can be drawn at any time.</summary>
    /// <exception cref="HtmlPageException">The browser could not be started or the page not loaded.</exception>
    IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken);
}

/// <summary>A page to open: the folder it is served from, its entry file and the size it is laid out at.</summary>
/// <param name="Folder">The folder holding the page's files; the page can reach nothing outside it.</param>
/// <param name="EntryFile">The HTML file to load, relative to <paramref name="Folder"/>, with <c>/</c> separators.</param>
/// <param name="Width">The width of the page in CSS pixels.</param>
/// <param name="Height">The height of the page in CSS pixels.</param>
/// <param name="DeviceScaleFactor">How many pixels of the frame one CSS pixel covers.</param>
/// <param name="VariablesJson">The variables the page starts with, as a JSON object; a page reads them as it loads.</param>
public sealed record HtmlPageRequest(
    string Folder, string EntryFile, int Width, int Height, float DeviceScaleFactor = 1f, string? VariablesJson = null);

/// <summary>An open page. Drawing is blocking and in order; the engine does not draw one page from two threads at once.</summary>
public interface IHtmlPage : IDisposable
{
    /// <summary>Whether the page defines <c>window.__hf</c>; one that does not is drawn as it is, whatever the time.</summary>
    bool HasFrameContract { get; }

    /// <summary>The length of the page in seconds, from <c>window.__hf.duration</c>, or null when it does not say.</summary>
    double? Duration { get; }

    /// <summary>
    /// Draws the page at <paramref name="seconds"/> with <paramref name="variablesJson"/> as its variables.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The frame as premultiplied BGRA in sRGB, <c>Width * DeviceScaleFactor</c> by <c>Height * DeviceScaleFactor</c>
    /// pixels, with nothing drawn left transparent. The caller owns it.
    /// </returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken);

    /// <summary>
    /// Draws the page as <see cref="Render(double, string?, CancellationToken)"/> does, and may hand the frame over as a texture of the GPU
    /// that the browser drew into, which the renderer samples without reading it into memory. A page that cannot do that gives its pixels.
    /// </summary>
    /// <returns>The frame, with the same pixels as <see cref="Render(double, string?, CancellationToken)"/> gives. The caller owns it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
        => HtmlFrame.FromBitmap(Render(seconds, variablesJson, cancellationToken));

    /// <summary>
    /// Draws one clip of a composition and nothing else of the page: the top-level timed clips of the composition, which are the
    /// elements with an <c>id</c> and <c>data-start</c> that no other timed element holds, are drawn one at a time, and the page
    /// itself, what is left without them, is drawn on its own.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="clipId">
    /// The <c>id</c> of the clip to draw, and of nothing else; empty for the page without any of its clips; null for the whole page.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The frame, as <see cref="Render(double, string?, CancellationToken)"/> gives it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    /// <remarks>
    /// A page that cannot draw a part of itself draws the whole of it, which is what the default does. A clip that is drawn on its own
    /// does not blend with the others, and what it composes with is up to the timeline.
    /// </remarks>
    Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        => Render(seconds, variablesJson, cancellationToken);

    /// <summary>
    /// Draws one clip of a composition, or the page without its clips, as <see cref="RenderFrame(double, string?, CancellationToken)"/>
    /// draws the page, and may hand the frame over as a texture of the GPU as it does.
    /// </summary>
    /// <param name="clipId">As in <see cref="Render(double, string?, string?, CancellationToken)"/>.</param>
    /// <returns>
    /// The frame, with the same pixels as <see cref="Render(double, string?, string?, CancellationToken)"/> gives. The caller owns it.
    /// </returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    HtmlFrame RenderFrame(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        => clipId is null
            ? RenderFrame(seconds, variablesJson, cancellationToken)
            : HtmlFrame.FromBitmap(Render(seconds, variablesJson, clipId, cancellationToken));

    /// <summary>
    /// Asks the browser where it lays out some elements of the page at <paramref name="seconds"/>, and what it does to them, without
    /// drawing the page.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="clipIds">The <c>id</c> of each element to measure.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>One measure for each id, in the order of the ids; null for a page that cannot measure, which is what the default is.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    IReadOnlyList<HtmlClipMeasure>? MeasureClips(
        double seconds, string? variablesJson, IReadOnlyList<string> clipIds, CancellationToken cancellationToken)
        => null;
}

/// <summary>Where a page lays out one of its elements, and what it or what it is inside does that a timeline cannot do.</summary>
/// <param name="ClipId">The <c>id</c> of the element.</param>
/// <param name="Found">Whether the page has an element with that id.</param>
/// <param name="Tag">The element's tag, in lower case.</param>
/// <param name="Visible">Whether the element is shown at that time: displayed, visible, not fully transparent, and not empty.</param>
/// <param name="Box">The border box as <c>[left, top, width, height]</c> in CSS pixels of the page, before the element's own transform.</param>
/// <param name="Matrix">
/// The six numbers <c>[a, b, c, d, e, f]</c> that take a point of the border box, counted from its top left corner, to a point of the
/// page: where the box is, and the element's own transform about its origin.
/// </param>
/// <param name="Content">The content box inside the border box, as <c>[left, top, width, height]</c> from its top left corner.</param>
/// <param name="ObjectFit">The computed <c>object-fit</c>, which says where the picture is inside the content box.</param>
/// <param name="ObjectPosition">The computed <c>object-position</c>.</param>
/// <param name="Opacity">The opacity of the element times that of everything it is inside.</param>
/// <param name="NaturalWidth">The width of the picture the browser has loaded, or 0 when it has none.</param>
/// <param name="NaturalHeight">The height of the picture the browser has loaded, or 0 when it has none.</param>
/// <param name="Unsupported">What the element, or what it is inside, does besides a position, a size, an opacity and a 2D transform.</param>
public sealed record HtmlClipMeasure(
    string ClipId,
    bool Found,
    string Tag,
    bool Visible,
    IReadOnlyList<double> Box,
    IReadOnlyList<double> Matrix,
    IReadOnlyList<double> Content,
    string ObjectFit,
    string ObjectPosition,
    double Opacity,
    double NaturalWidth,
    double NaturalHeight,
    IReadOnlyList<string> Unsupported);

/// <summary>Why a page could not be drawn.</summary>
public enum HtmlPageFailure
{
    /// <summary>The page, or the browser while it drew it, failed.</summary>
    Failed,

    /// <summary>The browser that draws pages is not installed, and was not installed when asked to.</summary>
    RendererMissing,

    /// <summary>The page's files are not there.</summary>
    PageMissing,
}

/// <summary>A page could not be opened or drawn.</summary>
public class HtmlPageException(string message, HtmlPageFailure failure = HtmlPageFailure.Failed, Exception? inner = null)
    : Exception(message, inner)
{
    public HtmlPageFailure Failure { get; } = failure;
}
