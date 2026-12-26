using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// Counts what a real browser is asked to draw, and can be told to draw one clip at a time, as the engine does with a provider that
/// does not draw several clips in one render. It is the seam for "one render per frame".
/// </summary>
internal sealed class CountingHtmlPageProvider(
    IHtmlPageProvider inner,
    bool supportsClipSets = true,
    bool supportsBackdrop = true,
    bool supportsReuse = false
) : IHtmlPageProvider
{
    private readonly Lock _lock = new();
    private readonly List<IHtmlPage> _pages = [];

    /// <summary>What each draw was asked for: the time, and the parts of the page; null for the whole page.</summary>
    public List<(double Seconds, HtmlClipSet? Parts)> Draws { get; } = [];

    /// <summary>What each question about the order of the clips was asked at, and what the page said.</summary>
    public List<(double Seconds, string Answer)> Orders { get; } = [];

    /// <summary>The time of each question about the clips, and whether it wanted their styles.</summary>
    public List<(double Seconds, bool Styles)> Questions { get; } = [];

    public int Opened { get; private set; }

    /// <summary>How many times a page was asked whether it is as it was, and how many times it said so; those frames are not draws.</summary>
    public int Compared { get; private set; }

    public int AsItWas { get; private set; }

    public int DrawCount
    {
        get
        {
            lock (_lock)
            {
                return Draws.Count;
            }
        }
    }

    public bool SupportsClipSets { get; } = supportsClipSets && inner.SupportsClipSets;

    public bool SupportsBackdrop { get; } = supportsBackdrop && inner.SupportsBackdrop;

    /// <summary>Whether the pages are asked whether they are as they were, and a draw that they did not make is not one.</summary>
    public bool SupportsReuse { get; } = supportsReuse;

    /// <summary>The parts of each draw over a picture of what is behind them, with the time.</summary>
    public List<(double Seconds, HtmlClipSet Parts)> DrawsOver { get; } = [];

    public void Reset()
    {
        lock (_lock)
        {
            Draws.Clear();
            DrawsOver.Clear();
        }
    }

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
    {
        IHtmlPage page = inner.Open(request, cancellationToken);
        lock (_lock)
        {
            Opened++;
            _pages.Add(page);
        }

        return new Page(this, page);
    }

    /// <summary>Closes every page that was opened through this, for a test that is done with them.</summary>
    public void CloseAll()
    {
        IHtmlPage[] pages;
        lock (_lock)
        {
            pages = [.. _pages];
            _pages.Clear();
        }

        foreach (IHtmlPage page in pages)
        {
            page.Dispose();
        }
    }

    private sealed class Page(CountingHtmlPageProvider owner, IHtmlPage page) : IHtmlPage
    {
        public bool HasFrameContract => page.HasFrameContract;

        public double? Duration => page.Duration;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            Note(seconds, HtmlClipSet.FromClipId(clipId));
            return page.Render(seconds, variablesJson, clipId, cancellationToken);
        }

        public Bitmap Render(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        )
        {
            if (!owner.SupportsClipSets && !clips.TryGetSingle(out _))
            {
                throw new NotSupportedException("This page draws one part of a composition at a time.");
            }

            Note(seconds, clips);
            return page.Render(seconds, variablesJson, clips, cancellationToken);
        }

        // The frames are the page's own, as the engine asks for them: a texture of the GPU where the page hands those over, and pixels
        // where it does not. A page that only had the bitmaps of its renders would take every frame through memory.
        public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            RenderFrame(seconds, variablesJson, clipId: null, cancellationToken);

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            string? clipId,
            CancellationToken cancellationToken
        )
        {
            Note(seconds, HtmlClipSet.FromClipId(clipId));
            return page.RenderFrame(seconds, variablesJson, clipId, cancellationToken);
        }

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        )
        {
            if (!owner.SupportsClipSets && !clips.TryGetSingle(out _))
            {
                throw new NotSupportedException("This page draws one part of a composition at a time.");
            }

            Note(seconds, clips);
            return page.RenderFrame(seconds, variablesJson, clips, cancellationToken);
        }

        public bool SupportsBackdrop => owner.SupportsBackdrop && page.SupportsBackdrop;

        // Only where the test asks for it: the page's own answer, and a draw that it did not make is not counted as one.
        public bool SupportsReuse => owner.SupportsReuse && page.SupportsReuse;

        public HtmlFrame? RenderFrameIfChanged(
            double seconds,
            string? variablesJson,
            HtmlClipSet? clips,
            HtmlFrame previous,
            CancellationToken cancellationToken
        )
        {
            HtmlFrame? frame = page.RenderFrameIfChanged(seconds, variablesJson, clips, previous, cancellationToken);
            lock (owner._lock)
            {
                owner.Compared++;
                if (frame is null)
                {
                    owner.AsItWas++;
                }
                else
                {
                    owner.Draws.Add((seconds, clips));
                }
            }

            return frame;
        }

        // A draw over what is behind the clips counts as a draw of its parts, and is told apart in a list of its own.
        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            Bitmap backdrop,
            CancellationToken cancellationToken
        )
        {
            lock (owner._lock)
            {
                owner.DrawsOver.Add((seconds, clips));
            }

            Note(seconds, clips);
            return page.RenderFrame(seconds, variablesJson, clips, backdrop, cancellationToken);
        }

        public IReadOnlyDictionary<string, int>? GetPaintOrder(
            double seconds,
            string? variablesJson,
            CancellationToken cancellationToken
        ) =>
            QueryClips(seconds, variablesJson, includeStyles: false, cancellationToken)
                ?.ToDictionary(static pair => pair.Key, static pair => pair.Value.PaintOrder, StringComparer.Ordinal);

        // The question the engine asks, which is about the order and, where something is behind the clips, about their styles too.
        public IReadOnlyDictionary<string, HtmlClipPaintInfo>? QueryClips(
            double seconds,
            string? variablesJson,
            bool includeStyles,
            CancellationToken cancellationToken
        )
        {
            IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips = owner.SupportsClipSets
                ? page.QueryClips(seconds, variablesJson, includeStyles, cancellationToken)
                : null;
            lock (owner._lock)
            {
                owner.Orders.Add(
                    (
                        seconds,
                        clips is null
                            ? "null"
                            : string.Join(
                                ",",
                                clips.OrderBy(p => p.Value.PaintOrder).Select(p => $"{p.Key}={p.Value.PaintOrder}")
                            )
                    )
                );
                owner.Questions.Add((seconds, includeStyles));
            }

            return clips;
        }

        public void Dispose() => page.Dispose();

        private void Note(double seconds, HtmlClipSet? parts)
        {
            lock (owner._lock)
            {
                owner.Draws.Add((seconds, parts));
            }
        }
    }
}
