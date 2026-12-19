using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Html;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>
/// Draws the pages of HTML clips with CEF, in the worker process: the engine asks for a page and for frames of it, and a
/// Chromium that stops takes the worker with it and nothing else.
/// </summary>
public sealed class CefHtmlPageProvider : IHtmlPageProvider
{
    private readonly HtmlWorkerClient _client;
    private readonly ICefInstallPolicy? _installPolicy;

    /// <param name="installPolicy">What to do when CEF is not installed; without one, the page cannot be drawn then.</param>
    /// <param name="client">The worker to draw with; by default the one the whole process shares.</param>
    public CefHtmlPageProvider(ICefInstallPolicy? installPolicy = null, HtmlWorkerClient? client = null)
    {
        _installPolicy = installPolicy;
        _client = client ?? new HtmlWorkerClient();
    }

    /// <summary>What happens when CEF is not installed, or null when nothing is done about it.</summary>
    public ICefInstallPolicy? InstallPolicy => _installPolicy;

    /// <summary>The pages draw several clips of a composition in one render, and say in what order the browser paints them.</summary>
    public bool SupportsClipSets => true;

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!File.Exists(Path.Combine(request.Folder, request.EntryFile)))
        {
            throw new HtmlPageException($"The HTML file '{request.EntryFile}' was not found.", HtmlPageFailure.PageMissing);
        }

        var options = new HtmlPageOptions
        {
            RootDirectory = request.Folder,
            EntryFile = request.EntryFile,
            Width = request.Width,
            Height = request.Height,
            DeviceScaleFactor = request.DeviceScaleFactor,
            VariablesJson = request.VariablesJson,
        };

        bool asked = false;
        while (true)
        {
            try
            {
                // The worker is asked from a pool thread, so a context the caller runs in cannot be waited on.
                HtmlPage page = Task.Run(() => _client.OpenPageAsync(options, cancellationToken), cancellationToken)
                    .GetAwaiter().GetResult();
                return new CefHtmlPage(page);
            }
            catch (HtmlRuntimeMissingException ex)
            {
                if (asked || _installPolicy is null)
                {
                    throw new HtmlPageException(ex.Message, HtmlPageFailure.RendererMissing, ex);
                }

                asked = true;
                if (!_installPolicy.TryEnsureInstalled(cancellationToken, out string? failure))
                {
                    throw new HtmlPageException(failure ?? ex.Message, HtmlPageFailure.RendererMissing, ex);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Not the caller's: the worker missed its start-up deadline, or was shut down while the page waited for it. A page
                // that fails to open is reported and not asked for again at once, which a cancellation is not.
                throw new HtmlPageException(
                    "The HTML renderer did not start in time, or was shut down while the page waited for it.", HtmlPageFailure.Failed, ex);
            }
            catch (Exception ex) when (ex is HtmlWorkerException or IOException or ObjectDisposedException)
            {
                throw new HtmlPageException(ex.Message, HtmlPageFailure.Failed, ex);
            }
        }
    }

    private sealed class CefHtmlPage : IHtmlPage
    {
        private static readonly ILogger s_logger = Log.CreateLogger<CefHtmlPage>();

        private readonly HtmlPage _page;
        private readonly HashSet<string> _reported = [];

        public CefHtmlPage(HtmlPage page)
        {
            _page = page;
            Report(page.Warnings);
        }

        public bool HasFrameContract => _page.HasFrameContract;

        public double? Duration => _page.Duration;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            => Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
            => ToBitmap(Draw(() => _page.RenderAsync(seconds, variablesJson, clipId, cancellationToken), cancellationToken));

        public Bitmap Render(double seconds, string? variablesJson, HtmlClipSet clips, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(clips);
            return ToBitmap(Draw(() => _page.RenderAsync(seconds, variablesJson, clips, cancellationToken), cancellationToken));
        }

        public IReadOnlyDictionary<string, int>? GetPaintOrder(double seconds, string? variablesJson, CancellationToken cancellationToken)
            => Draw(() => _page.QueryPaintOrderAsync(seconds, variablesJson, cancellationToken), cancellationToken);

        // The worker is asked from a pool thread, so a context the caller runs in cannot be waited on.
        private static T Draw<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
        {
            try
            {
                return Task.Run(ask, cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HtmlWorkerException or IOException or ObjectDisposedException)
            {
                throw new HtmlPageException(ex.Message, HtmlPageFailure.Failed, ex);
            }
        }

        private Bitmap ToBitmap(HtmlPageFrame frame)
        {
            using (frame)
            {
                Report(frame.Warnings);
                var bitmap = new Bitmap(
                    frame.PixelWidth, frame.PixelHeight, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
                try
                {
                    CopyPixels(frame, bitmap);
                    return bitmap;
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }
        }

        public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
            double seconds, string? variablesJson, IReadOnlyList<string> clipIds, CancellationToken cancellationToken)
        {
            HtmlMeasureClipsResponse response;
            try
            {
                response = Task.Run(() => _page.MeasureClipsAsync(seconds, variablesJson, clipIds, cancellationToken), cancellationToken)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HtmlWorkerException or IOException or ObjectDisposedException)
            {
                throw new HtmlPageException(ex.Message, HtmlPageFailure.Failed, ex);
            }

            Report(response.Warnings);
            return
            [
                .. response.Clips.Select(clip => new HtmlClipMeasure(
                    clip.ClipId,
                    clip.Found,
                    clip.Tag,
                    clip.Visible,
                    clip.Box,
                    clip.Matrix,
                    clip.Content,
                    clip.ObjectFit,
                    clip.ObjectPosition,
                    clip.Opacity,
                    clip.NaturalWidth,
                    clip.NaturalHeight,
                    clip.Unsupported)),
            ];
        }

        private static void CopyPixels(HtmlPageFrame frame, Bitmap bitmap)
        {
            ReadOnlySpan<byte> source = frame.Pixels.Span;
            Span<byte> target = bitmap.GetPixelSpan();
            int rowBytes = frame.PixelWidth * 4;
            if (bitmap.RowBytes == rowBytes && target.Length >= source.Length)
            {
                source.CopyTo(target);
                return;
            }

            for (int y = 0; y < frame.PixelHeight; y++)
            {
                source.Slice(y * rowBytes, rowBytes).CopyTo(target.Slice(y * bitmap.RowBytes, rowBytes));
            }
        }

        private void Report(IReadOnlyList<string> warnings)
        {
            // A page that complains does it on every frame; each complaint is logged once.
            foreach (string warning in warnings)
            {
                if (_reported.Count < 64 && _reported.Add(warning))
                {
                    s_logger.LogWarning("An HTML page reported: {Warning}", warning);
                }
            }
        }

        public void Dispose()
        {
            try
            {
                Task.Run(async () => await _page.DisposeAsync()).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HtmlWorkerException or IOException or ObjectDisposedException)
            {
                s_logger.LogDebug(ex, "An HTML page did not close cleanly");
            }
        }
    }
}
