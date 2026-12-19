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
    /// Draws the page as <see cref="Render"/> does, and may hand the frame over as a texture of the GPU that the browser drew into, which
    /// the renderer samples without reading it into memory. A page that cannot do that gives its pixels.
    /// </summary>
    /// <returns>The frame, with the same pixels as <see cref="Render"/> gives. The caller owns it.</returns>
    /// <exception cref="HtmlPageException">The page or the browser failed; the page is not usable afterwards.</exception>
    HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
        => HtmlFrame.FromBitmap(Render(seconds, variablesJson, cancellationToken));
}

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
