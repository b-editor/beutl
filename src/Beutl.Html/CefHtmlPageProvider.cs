using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
    /// <summary>
    /// The environment variable that turns the textures of the GPU off (<c>0</c>) for a process: every frame is then read into
    /// memory, as on a system that has no textures to give.
    /// </summary>
    public const string SharedTexturesVariable = "BEUTL_HTML_SHARED_TEXTURE";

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

    /// <summary>The pages draw clips over a picture of what is behind them, which the browser shows as the bottom of its composition.</summary>
    public bool SupportsBackdrop => true;

    /// <summary>
    /// Whether the pages are opened to hand their frames over as textures of the GPU where the system can. A page that cannot, or
    /// whose texture fails, gives its pixels as it always did. Off with <see cref="SharedTexturesVariable"/> set to <c>0</c>.
    /// </summary>
    public bool UseSharedTextures { get; init; } = Environment.GetEnvironmentVariable(SharedTexturesVariable) != "0";

    /// <summary>Whether CEF is not installed and a policy would install it, which an output render waits for before it draws pages.</summary>
    public bool NeedsPreparationForOutput => _installPolicy is not null && !_client.Process.IsRuntimeInstalled;

    /// <summary>
    /// Has CEF installed before a render that writes its output draws, if it is not: the policy downloads it, or joins the download that
    /// is under way, and this completes when that ends, off the thread that draws, so that the pages are not left empty. It does not
    /// fail for a download that did not work; the pages then say why they could not be drawn.
    /// </summary>
    public async ValueTask PrepareForOutputAsync(CancellationToken cancellationToken)
    {
        if (NeedsPreparationForOutput)
        {
            await _installPolicy!.WaitForInstallAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!File.Exists(Path.Combine(request.Folder, request.EntryFile)))
        {
            throw new HtmlPageException(
                $"The HTML file '{request.EntryFile}' was not found.",
                HtmlPageFailure.PageMissing
            );
        }

        var options = new HtmlPageOptions
        {
            RootDirectory = request.Folder,
            EntryFile = request.EntryFile,
            Width = request.Width,
            Height = request.Height,
            DeviceScaleFactor = request.DeviceScaleFactor,
            VariablesJson = request.VariablesJson,
            SharedTextures = UseSharedTextures,
        };

        bool asked = false;
        while (true)
        {
            try
            {
                // Avoid a ThreadPool hop when the caller has no SynchronizationContext.
                HtmlPage page = SynchronizationContext.Current is null
                    ? _client.OpenPageAsync(options, cancellationToken).GetAwaiter().GetResult()
                    : Task.Run(() => _client.OpenPageAsync(options, cancellationToken), cancellationToken)
                        .GetAwaiter()
                        .GetResult();
                return new CefHtmlPage(page, texturesWanted: UseSharedTextures);
            }
            catch (HtmlRuntimeMissingException ex)
            {
                if (asked || _installPolicy is null)
                {
                    throw new HtmlPageException(ex.Message, HtmlPageFailure.RendererMissing, ex);
                }

                asked = true;
                CefInstallResult result = _installPolicy.Ensure(cancellationToken);
                if (!result.Installed)
                {
                    // A browser that is being downloaded is told apart from one that cannot be had: the page is drawn when it is
                    // installed, and the engine does not report that as a failure.
                    throw new HtmlPageException(
                        result.Failure ?? ex.Message,
                        result.Installing ? HtmlPageFailure.RendererInstalling : HtmlPageFailure.RendererMissing,
                        ex
                    );
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Not the caller's: the worker missed its start-up deadline, or was shut down while the page waited for it. A page
                // that fails to open is reported and not asked for again at once, which a cancellation is not.
                throw new HtmlPageException(
                    "The HTML renderer did not start in time, or was shut down while the page waited for it.",
                    HtmlPageFailure.Failed,
                    ex
                );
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

        // The worker serves a page from an address of its own, https://hc-<id>.invalid/, new for every tab that the page is open in, and the
        // browser writes it into the stack of an error. It means nothing to whoever reads the warning, and the same complaint of the same
        // page would read differently by tab, so it is taken off and the page's own paths are what is left.
        private static readonly Regex s_pageOrigin = new(
            @"https://hc-[^/\s)]+\.invalid/?",
            RegexOptions.CultureInvariant
        );

        private readonly HtmlPage _page;
        private readonly HashSet<string> _reported = [];

        private readonly HtmlSharedTextureKind? _kind;

        // What the worker called each frame it drew, for the question whether the page is as it was when it drew it. A frame that is gone
        // is not asked about.
        private readonly ConditionalWeakTable<HtmlFrame, StampBox> _stamps = new();

        // Whether the frames are asked for as textures. A texture that this process could not open turns it off for the page.
        private bool _textures;

        public CefHtmlPage(HtmlPage page, bool texturesWanted)
        {
            _page = page;
            _kind = HtmlPage.ParseSharedTextureKind(page.SharedTextureKind);
            _textures = texturesWanted && _kind is not null;
            Said(page.Warnings);
        }

        public bool HasFrameContract => _page.HasFrameContract;

        public double? Duration => _page.Duration;

        public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            RenderFrame(seconds, variablesJson, clipId: null, cancellationToken);

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            string? clipId,
            CancellationToken cancellationToken
        ) =>
            RenderFrame(requirePixels =>
                RenderPageDirect(seconds, variablesJson, clipId, requirePixels, cancellationToken)
            );

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        )
        {
            ArgumentNullException.ThrowIfNull(clips);
            return RenderFrame(requirePixels =>
                RenderPageDirect(seconds, variablesJson, clips, requirePixels, cancellationToken)
            );
        }

        public bool SupportsBackdrop => true;

        public bool SupportsReuse => true;

        public HtmlFrame? RenderFrameIfChanged(
            double seconds,
            string? variablesJson,
            HtmlClipSet? clips,
            HtmlFrame previous,
            CancellationToken cancellationToken
        )
        {
            ArgumentNullException.ThrowIfNull(previous);
            long since = _stamps.TryGetValue(previous, out StampBox? known) ? known.Value : 0;
            // A frame that is asked for again, because the texture of the first could not be opened, is not asked about.
            bool asked = false;
            return RenderFrameOrUnchanged(requirePixels =>
            {
                long compared = asked ? 0 : since;
                asked = true;
                return Draw(
                    () =>
                        _page.RenderDirectAsync(
                            seconds,
                            variablesJson,
                            clips,
                            requirePixels,
                            compared,
                            cancellationToken
                        ),
                    cancellationToken
                );
            });
        }

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            Bitmap backdrop,
            CancellationToken cancellationToken
        )
        {
            ArgumentNullException.ThrowIfNull(clips);
            ArgumentNullException.ThrowIfNull(backdrop);
            // The picture is the frame's own format; anything else is brought to it.
            using Bitmap? converted =
                backdrop.ColorType == BitmapColorType.Bgra8888
                && backdrop.AlphaType == BitmapAlphaType.Premul
                && backdrop.ColorSpace == BitmapColorSpace.Srgb
                    ? null
                    : backdrop.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
            Bitmap source = converted ?? backdrop;
            // The frame is drawn back over the picture it was made from, once and at once, so it is read into memory: a texture of the GPU
            // would have to outlive a draw that the renderer has not submitted when this returns.
            HtmlPage.DirectRenderResult rendered = Draw(
                () =>
                    _page.RenderOverDirectAsync(
                        seconds,
                        variablesJson,
                        clips,
                        source,
                        requirePixels: true,
                        cancellationToken
                    ),
                cancellationToken
            );
            IReadOnlyList<string> warnings = Said(rendered.Warnings);
            return HtmlFrame.FromBitmap(rendered.Bitmap!, warnings);
        }

        private HtmlFrame RenderFrame(Func<bool, HtmlPage.DirectRenderResult?> render) =>
            RenderFrameOrUnchanged(render)
            ?? throw new HtmlPageException(
                "The page said that nothing had changed, and was not asked.",
                HtmlPageFailure.Failed
            );

        // Null where the page says that it is as it was at the frame that the render was asked to compare with.
        private HtmlFrame? RenderFrameOrUnchanged(Func<bool, HtmlPage.DirectRenderResult?> render)
        {
            // What the page reported to the draw that asked for a texture, when the texture could not be opened and the page is drawn again.
            IReadOnlyList<string> earlier = [];

            // A kind that this thread cannot open now (Windows opens a texture on the render thread only) is a frame of pixels, this time.
            if (_textures && _kind is { } kind && HtmlFrame.CanOpenSharedTextures(kind))
            {
                if (render(false) is not { } textured)
                {
                    return null;
                }

                IReadOnlyList<string> warnings = Said(textured.Warnings);
                if (textured.SharedTexture is not { } texture)
                {
                    // The worker could not make a texture of this frame, and wrote the pixels.
                    return Stamped(HtmlFrame.FromBitmap(textured.Bitmap!, warnings), textured.Stamp);
                }

                if (HtmlFrame.FromSharedTexture(texture, warnings) is { } opened)
                {
                    return Stamped(opened, textured.Stamp);
                }

                earlier = warnings;

                // This process cannot open the texture, so the page is asked for pixels, from now on as well.
                _textures = false;
                s_logger.LogWarning(
                    "The renderer could not open a texture of an HTML page; the page's frames are read into memory instead"
                );
            }

            if (render(true) is not { } pixels)
            {
                return null;
            }

            IReadOnlyList<string> said = Said(pixels.Warnings);
            // The second draw is the second seek at the time, and a page that reports once reported it to the first.
            return Stamped(HtmlFrame.FromBitmap(pixels.Bitmap!, HtmlWarnings.Join(earlier, said)), pixels.Stamp);
        }

        // The stamp is what the worker answers to a question whether the page is as it was when it drew the frame.
        private HtmlFrame Stamped(HtmlFrame frame, long stamp)
        {
            if (stamp != 0)
            {
                _stamps.AddOrUpdate(frame, new StampBox(stamp));
            }

            return frame;
        }

        private sealed class StampBox(long value)
        {
            public long Value { get; } = value;
        }

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            HtmlPage.DirectRenderResult rendered = RenderPageDirect(
                seconds,
                variablesJson,
                clipId,
                requirePixels: true,
                cancellationToken
            )
                ?? throw new HtmlPageException(
                    "The page said that nothing had changed, and was not asked.",
                    HtmlPageFailure.Failed
                );
            Said(rendered.Warnings);
            return rendered.Bitmap!;
        }

        public Bitmap Render(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        )
        {
            ArgumentNullException.ThrowIfNull(clips);
            HtmlPage.DirectRenderResult rendered = RenderPageDirect(
                seconds,
                variablesJson,
                clips,
                requirePixels: true,
                cancellationToken
            )
                ?? throw new HtmlPageException(
                    "The page said that nothing had changed, and was not asked.",
                    HtmlPageFailure.Failed
                );
            Said(rendered.Warnings);
            return rendered.Bitmap!;
        }

        public IReadOnlyDictionary<string, int>? GetPaintOrder(
            double seconds,
            string? variablesJson,
            CancellationToken cancellationToken
        ) => Draw(() => _page.QueryPaintOrderAsync(seconds, variablesJson, cancellationToken), cancellationToken);

        public IReadOnlyDictionary<string, HtmlClipPaintInfo>? QueryClips(
            double seconds,
            string? variablesJson,
            bool includeStyles,
            CancellationToken cancellationToken
        ) =>
            Draw(
                () => _page.QueryClipsAsync(seconds, variablesJson, includeStyles, cancellationToken),
                cancellationToken
            );

        private HtmlPage.DirectRenderResult? RenderPageDirect(
            double seconds,
            string? variablesJson,
            string? clipId,
            bool requirePixels,
            CancellationToken cancellationToken
        ) =>
            Draw(
                () =>
                    _page.RenderDirectAsync(seconds, variablesJson, clipId, requirePixels, since: 0, cancellationToken),
                cancellationToken
            );

        private HtmlPage.DirectRenderResult? RenderPageDirect(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            bool requirePixels,
            CancellationToken cancellationToken
        ) =>
            Draw(
                () =>
                    _page.RenderDirectAsync(seconds, variablesJson, clips, requirePixels, since: 0, cancellationToken),
                cancellationToken
            );

        // When there is no SynchronizationContext on this thread, await directly to avoid a ThreadPool hop per frame.
        private static T Draw<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
        {
            try
            {
                return SynchronizationContext.Current is null
                    ? ask().GetAwaiter().GetResult()
                    : Task.Run(ask, cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HtmlWorkerException or IOException or ObjectDisposedException)
            {
                throw new HtmlPageException(ex.Message, HtmlPageFailure.Failed, ex);
            }
        }

        public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
            double seconds,
            string? variablesJson,
            IReadOnlyList<string> clipIds,
            CancellationToken cancellationToken
        )
        {
            HtmlMeasureClipsResponse response = Draw(
                () => _page.MeasureClipsAsync(seconds, variablesJson, clipIds, cancellationToken),
                cancellationToken
            );

            Said(response.Warnings);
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
                    clip.Unsupported
                )),
            ];
        }

        // What the page reported, as the people who read it should have it: without the worker's own addresses. It goes to the log, and
        // returns for the frame that it was reported with, which carries it to the clips that show the frame.
        private IReadOnlyList<string> Said(IReadOnlyList<string> warnings)
        {
            if (warnings.Count == 0)
            {
                return warnings;
            }

            string[] said = new string[warnings.Count];
            for (int i = 0; i < said.Length; i++)
            {
                said[i] = s_pageOrigin.Replace(warnings[i], "");
            }

            // A page that complains does it on every frame; each complaint is logged once.
            foreach (string warning in said)
            {
                if (_reported.Count < 64 && _reported.Add(warning))
                {
                    s_logger.LogWarning("An HTML page reported: {Warning}", warning);
                }
            }

            return said;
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
