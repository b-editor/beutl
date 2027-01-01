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

    /// <summary>
    /// Whether the pages that this opens draw several clips of a composition in one render, and say in what order the page paints them.
    /// Clips that are next to each other on the timeline are drawn together then, so that the browser composes them; without it, each
    /// clip is drawn on its own and Beutl composes the pictures.
    /// </summary>
    bool SupportsClipSets => false;

    /// <summary>
    /// Whether the pages that this opens can draw clips over a picture that the engine hands them as what is behind the clips
    /// (<see cref="IHtmlPage.RenderFrame(double, string?, HtmlClipSet, Bitmap, CancellationToken)"/>), which a clip whose style reads what
    /// Beutl drew under it needs where Beutl has no equivalent of what it reads. Without it, such a clip is drawn as the page draws it.
    /// </summary>
    bool SupportsBackdrop => false;

    /// <summary>
    /// Whether <see cref="PrepareForOutputAsync"/> has something to wait for now, such as a browser that is not installed yet. A render
    /// that writes its output asks this before it looks for the pages it draws, so that it costs nothing once the provider is ready. It
    /// is read from any thread and does not wait.
    /// </summary>
    bool NeedsPreparationForOutput => false;

    /// <summary>
    /// Called before a render that writes what it draws (an export, an image saved to a file) and draws pages, once for the render and
    /// off the render thread, when <see cref="NeedsPreparationForOutput"/> is true, so that a provider whose browser is not there yet can
    /// have it ready here and the pages are not left empty. A render that is only looked at does not call it: it draws what it can, and
    /// the rest when the browser is there.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <remarks>
    /// It does not fail for want of a browser: a browser that cannot be had is what <see cref="Open"/> reports, with the reason. The default
    /// has nothing to prepare.
    /// </remarks>
    ValueTask PrepareForOutputAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

/// <summary>A page to open: the folder it is served from, its entry file and the size it is laid out at.</summary>
/// <param name="Folder">The folder holding the page's files; the page can reach nothing outside it.</param>
/// <param name="EntryFile">The HTML file to load, relative to <paramref name="Folder"/>, with <c>/</c> separators.</param>
/// <param name="Width">The width of the page in CSS pixels.</param>
/// <param name="Height">The height of the page in CSS pixels.</param>
/// <param name="DeviceScaleFactor">How many pixels of the frame one CSS pixel covers.</param>
/// <param name="VariablesJson">The variables the page starts with, as a JSON object; a page reads them as it loads.</param>
public sealed record HtmlPageRequest(
    string Folder, string EntryFile, int Width, int Height, float DeviceScaleFactor = 1f, string? VariablesJson = null)
{
    /// <summary>
    /// What the page loads in place of what <see cref="EntryFile"/> holds, such as an earlier text of the file, or null for the file itself.
    /// Everything else still comes from <see cref="Folder"/>.
    /// </summary>
    public string? EntryText { get; init; }
}

/// <summary>An open page. Drawing is blocking and in order; the engine does not draw one page from two threads at once.</summary>
public interface IHtmlPage : IDisposable
{
    /// <summary>Whether the page defines <c>window.__hf</c>; one that does not is drawn as it is, whatever the time.</summary>
    bool HasFrameContract { get; }

    /// <summary>
    /// The length of the page in seconds, from <c>window.__hf.duration</c>, or null when it does not say, as the page said it last: when
    /// it was opened, and after every call that draws it or asks it. A page reads its variables while it loads, so one that is called with a
    /// new set of them loads again, and its length can be another; this is the length for the variables of the last call, and the engine reads
    /// it after each call, for the set that the call was made with.
    /// </summary>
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
    /// Draws the parts of the page that <paramref name="clips"/> names, in one render, and nothing else of the page: the clips of the
    /// set are composed by the page as it says, so a clip that blends with or filters what is behind it sees the clips below it.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="clips">What is drawn: the page itself, and the clips by their <c>id</c>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The frame, as <see cref="Render(double, string?, CancellationToken)"/> gives it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    /// <exception cref="NotSupportedException">The set names more than one part, and the page can draw one at a time only.</exception>
    /// <remarks>
    /// The engine asks for a set of several parts only of a provider whose <see cref="IHtmlPageProvider.SupportsClipSets"/> is true. A set of one
    /// part is drawn as <see cref="Render(double, string?, string?, CancellationToken)"/> draws it.
    /// </remarks>
    Bitmap Render(double seconds, string? variablesJson, HtmlClipSet clips, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return clips.TryGetSingle(out string? clipId)
            ? Render(seconds, variablesJson, clipId, cancellationToken)
            : throw new NotSupportedException("This page draws one part of a composition at a time.");
    }

    /// <summary>
    /// Says in what order the page paints the top-level timed clips of the composition: a clip with a greater number is painted above one
    /// with a smaller number, where the page is at <paramref name="seconds"/>.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>, so that clips that the page builds in its seek are there.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The number of each clip by its <c>id</c>, counted from 1: 0 for a clip that the page has and that paints nothing at that time, which
    /// is where it does not matter. A clip that is not in the answer is one that the page does not know, and the engine does not draw it
    /// together with the clips around it. Null when the page cannot say, which is what the default does.
    /// </returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    /// <remarks>
    /// A page can stack its clips differently as it plays, so the engine asks for each time that it draws, and keeps the answer for that
    /// time only. A page that answers null is not asked again.
    /// </remarks>
    IReadOnlyDictionary<string, int>? GetPaintOrder(double seconds, string? variablesJson, CancellationToken cancellationToken) => null;

    /// <summary>
    /// Says what the page knows of its top-level timed clips where it is at <paramref name="seconds"/>: where it paints each, and, if
    /// asked, what the style of each does to what is behind it.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>, so that clips that the page builds in its seek are there.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="includeStyles">
    /// Whether to read the computed style of each clip and of what is in it as well, which takes time that grows with the number of
    /// elements in the clips.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// One entry for each clip that the page has, by its <c>id</c>, with the paint order as <see cref="GetPaintOrder"/> numbers it; null
    /// when the page cannot say. The default says the paint order as <see cref="GetPaintOrder"/> does, and nothing of the styles.
    /// </returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    IReadOnlyDictionary<string, HtmlClipPaintInfo>? QueryClips(
        double seconds, string? variablesJson, bool includeStyles, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, int>? order = GetPaintOrder(seconds, variablesJson, cancellationToken);
        if (order is null)
        {
            return null;
        }

        var clips = new Dictionary<string, HtmlClipPaintInfo>(order.Count, StringComparer.Ordinal);
        foreach ((string id, int rank) in order)
        {
            clips[id] = new HtmlClipPaintInfo(rank);
        }

        return clips;
    }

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
    /// Draws the parts of the page that <paramref name="clips"/> names as <see cref="Render(double, string?, HtmlClipSet, CancellationToken)"/>
    /// does, and may hand the frame over as a texture of the GPU, as <see cref="RenderFrame(double, string?, string?, CancellationToken)"/> does.
    /// </summary>
    /// <returns>The frame, with the same pixels as the render of the set gives. The caller owns it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    /// <exception cref="NotSupportedException">The set names more than one part, and the page can draw one at a time only.</exception>
    HtmlFrame RenderFrame(double seconds, string? variablesJson, HtmlClipSet clips, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return clips.TryGetSingle(out string? clipId)
            ? RenderFrame(seconds, variablesJson, clipId, cancellationToken)
            : HtmlFrame.FromBitmap(Render(seconds, variablesJson, clips, cancellationToken));
    }

    /// <summary>
    /// Whether the page can draw clips over a picture that is handed to it as what is behind them, which
    /// <see cref="RenderFrame(double, string?, HtmlClipSet, Bitmap, CancellationToken)"/> does.
    /// </summary>
    bool SupportsBackdrop => false;

    /// <summary>
    /// Draws the parts of the page that <paramref name="clips"/> names over <paramref name="backdrop"/>, a picture of what is behind them:
    /// it is the bottom of the composition for this frame, so a clip that blends with or filters what is behind it reads it, as it reads
    /// whatever the page paints before it. The frame is what the page shows of the parts and of the backdrop together, and covers the
    /// backdrop wherever the page has a pixel to show.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="clips">The clips that are drawn; the set has no page of its own, whose pixels would be those of the backdrop.</param>
    /// <param name="backdrop">
    /// What is behind the clips, as premultiplied BGRA in sRGB: the size of a frame of the page, <c>Width * DeviceScaleFactor</c> by
    /// <c>Height * DeviceScaleFactor</c> pixels, as the frames that the page draws are.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The frame, as <see cref="RenderFrame(double, string?, HtmlClipSet, CancellationToken)"/> gives it. The caller owns it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    /// <exception cref="NotSupportedException">The page cannot draw over a backdrop, which <see cref="SupportsBackdrop"/> says.</exception>
    HtmlFrame RenderFrame(double seconds, string? variablesJson, HtmlClipSet clips, Bitmap backdrop, CancellationToken cancellationToken)
        => throw new NotSupportedException("This page cannot draw clips over a picture of what is behind them.");

    /// <summary>
    /// Whether the page can say that it is as it was when it drew a frame, so that the frame stands for the frame at another time
    /// (<see cref="RenderFrameIfChanged"/>). Without it, a frame is drawn for every time that is asked for.
    /// </summary>
    bool SupportsReuse => false;

    /// <summary>
    /// Draws the page as <see cref="RenderFrame(double, string?, HtmlClipSet, CancellationToken)"/> does, unless the page, put at
    /// <paramref name="seconds"/>, is as it was when it drew <paramref name="previous"/>: it paints the same pixels then, and nothing is drawn.
    /// </summary>
    /// <param name="seconds">The time handed to <c>seek</c>.</param>
    /// <param name="variablesJson">A JSON object of variable values, or null to leave them as they are.</param>
    /// <param name="clips">What is drawn; null draws the whole page. It is what <paramref name="previous"/> drew.</param>
    /// <param name="previous">A frame that this page drew of the same parts with the same variables, which the caller still holds.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The frame, which the caller owns; or null when the page is as it was when it drew <paramref name="previous"/>, which is then the frame
    /// of <paramref name="seconds"/>. A page says null only if it is sure: whatever it cannot tell, such as a canvas that a script paints, is
    /// drawn, and so is a page that reported something while it was put at <paramref name="seconds"/> (<see cref="HtmlFrame.Warnings"/>), since
    /// what it reports belongs to the frame of that time and an earlier frame cannot carry it. The default draws every time.
    /// </returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    HtmlFrame? RenderFrameIfChanged(
        double seconds, string? variablesJson, HtmlClipSet? clips, HtmlFrame previous, CancellationToken cancellationToken)
        => clips is null
            ? RenderFrame(seconds, variablesJson, cancellationToken)
            : RenderFrame(seconds, variablesJson, clips, cancellationToken);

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

    /// <summary>
    /// The browser that draws pages is not installed yet and is being downloaded. That is not a failure: the page is drawn once it is
    /// installed, and it is asked again by every frame until then.
    /// </summary>
    RendererInstalling,
}

/// <summary>A page could not be opened or drawn.</summary>
public class HtmlPageException(string message, HtmlPageFailure failure = HtmlPageFailure.Failed, Exception? inner = null)
    : Exception(message, inner)
{
    public HtmlPageFailure Failure { get; } = failure;
}
