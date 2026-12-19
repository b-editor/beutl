using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// Counts what a real browser is asked to draw, and can be told to draw one clip at a time, as the engine does with a provider that
/// does not draw several clips in one render. It is the seam for "one render per frame".
/// </summary>
internal sealed class CountingHtmlPageProvider(IHtmlPageProvider inner, bool supportsClipSets = true) : IHtmlPageProvider
{
    private readonly Lock _lock = new();

    /// <summary>What each draw was asked for: the time, and the parts of the page; null for the whole page.</summary>
    public List<(double Seconds, HtmlClipSet? Parts)> Draws { get; } = [];

    /// <summary>What each question about the order of the clips was asked at, and what the page said.</summary>
    public List<(double Seconds, string Answer)> Orders { get; } = [];

    public int Opened { get; private set; }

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

    public void Reset()
    {
        lock (_lock)
        {
            Draws.Clear();
        }
    }

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
    {
        IHtmlPage page = inner.Open(request, cancellationToken);
        lock (_lock)
        {
            Opened++;
        }

        return new Page(this, page);
    }

    private sealed class Page(CountingHtmlPageProvider owner, IHtmlPage page) : IHtmlPage
    {
        public bool HasFrameContract => page.HasFrameContract;

        public double? Duration => page.Duration;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            => Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            Note(seconds, HtmlClipSet.FromClipId(clipId));
            return page.Render(seconds, variablesJson, clipId, cancellationToken);
        }

        public Bitmap Render(double seconds, string? variablesJson, HtmlClipSet clips, CancellationToken cancellationToken)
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
        public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
            => RenderFrame(seconds, variablesJson, clipId: null, cancellationToken);

        public HtmlFrame RenderFrame(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            Note(seconds, HtmlClipSet.FromClipId(clipId));
            return page.RenderFrame(seconds, variablesJson, clipId, cancellationToken);
        }

        public HtmlFrame RenderFrame(double seconds, string? variablesJson, HtmlClipSet clips, CancellationToken cancellationToken)
        {
            if (!owner.SupportsClipSets && !clips.TryGetSingle(out _))
            {
                throw new NotSupportedException("This page draws one part of a composition at a time.");
            }

            Note(seconds, clips);
            return page.RenderFrame(seconds, variablesJson, clips, cancellationToken);
        }

        public IReadOnlyDictionary<string, int>? GetPaintOrder(double seconds, string? variablesJson, CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<string, int>? order = owner.SupportsClipSets ? page.GetPaintOrder(seconds, variablesJson, cancellationToken) : null;
            lock (owner._lock)
            {
                owner.Orders.Add((seconds, order is null ? "null" : string.Join(",", order.OrderBy(p => p.Value).Select(p => $"{p.Key}={p.Value}"))));
            }

            return order;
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
