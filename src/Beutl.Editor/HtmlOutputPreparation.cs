using Beutl.Composition;
using Beutl.Graphics.Rendering;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

/// <summary>
/// What a render that writes its output does before it draws: when the browser that draws HTML pages is not there and the scene has
/// pages to draw, it waits for the browser, so that the pages are not left empty. The editor's preview does not wait: it draws
/// everything else while the browser is downloaded, and the pages when it is there.
/// </summary>
internal static class HtmlOutputPreparation
{
    /// <summary>
    /// Has the browser of HTML pages ready, if it is not and what is rendered draws any page: an export of <paramref name="range"/>, or a
    /// frame, which is a range that is empty. It is awaited before the render goes to the render thread, so that a download does not hold
    /// the preview up, which draws on that thread. It costs nothing once the browser is there: the scene is not looked at then.
    /// </summary>
    /// <param name="scene">The scene that is rendered.</param>
    /// <param name="range">The part of the scene that is rendered, in the scene's time.</param>
    /// <param name="frameRate">The frame rate of the render; null for the scene's own.</param>
    /// <param name="decoders">What the render draws pages with; without a browser there is nothing to prepare.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    public static async ValueTask PrepareAsync(
        Scene scene,
        TimeRange range,
        Rational? frameRate,
        DecoderRegistry? decoders,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(scene);

        // Asked before the scene is walked, which takes the render thread: the browser is there on every render but the first, and
        // an export of a scene without a page would otherwise pay for the walk each time.
        if (decoders?.HtmlPages is not { NeedsPreparationForOutput: true } provider)
        {
            return;
        }

        // The scene is walked on the thread that owns it, as the checks of what an export reads are.
        bool drawsPages = await RenderThread
            .Dispatcher.InvokeAsync(() => DrawsPages(scene, range, frameRate), ct: cancellationToken)
            .ConfigureAwait(false);
        if (drawsPages)
        {
            await provider.PrepareForOutputAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the render of <paramref name="range"/> draws an HTML page: an enabled clip that is active in it, in this scene or in one
    /// it shows, whose file is there. A page that is not there is not drawn, and a render that needs its file fails before it draws.
    /// </summary>
    internal static bool DrawsPages(Scene scene, TimeRange range, Rational? frameRate)
    {
        var visitedScenes = new HashSet<(Scene, CompositionTarget?)>();
        Rational rate = frameRate ?? scene.GetFrameRate();
        foreach (
            IFileSource source in ProxySourceEnumerator.EnumerateRenderableSceneSources(
                scene,
                visitedScenes,
                CompositionTarget.Graphics,
                range,
                rate,
                range.Start
            )
        )
        {
            if (source is HtmlSource && source.Uri is { IsFile: true } uri && File.Exists(uri.LocalPath))
            {
                return true;
            }
        }

        return false;
    }
}
