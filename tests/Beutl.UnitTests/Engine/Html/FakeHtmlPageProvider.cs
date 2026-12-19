using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// A browser that draws no pages: it keeps what it was asked and answers with a picture whose red channel says the time,
/// so the tests need no CEF. The left half of a frame is opaque and the right half is left transparent.
/// </summary>
internal sealed class FakeHtmlPageProvider : IHtmlPageProvider
{
    private readonly Lock _lock = new();
    private int _disposedPages;

    public List<HtmlPageRequest> Opened { get; } = [];

    public List<(double Seconds, string? Variables)> Renders { get; } = [];

    /// <summary>The time and the clip of each draw; the clip is null for a draw of the whole page.</summary>
    public List<(double Seconds, string? ClipId)> RenderedClips { get; } = [];

    public int DisposedPages => Volatile.Read(ref _disposedPages);

    public double? Duration { get; set; } = 2;

    public bool HasFrameContract { get; set; } = true;

    /// <summary>Returns what opening a page throws, or null to let it open.</summary>
    public Func<HtmlPageRequest, Exception?>? OpenFailure { get; set; }

    /// <summary>Returns what drawing throws, or null to let it draw.</summary>
    public Func<double, string?, Exception?>? RenderFailure { get; set; }

    /// <summary>Draws a frame in place of the default picture.</summary>
    public Func<HtmlPageRequest, double, string?, Bitmap>? Draw { get; set; }

    public int RenderCount
    {
        get
        {
            lock (_lock)
            {
                return Renders.Count;
            }
        }
    }

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            Opened.Add(request);
        }

        if (OpenFailure?.Invoke(request) is { } failure)
        {
            throw failure;
        }

        return new Page(this, request);
    }

    /// <summary>The red channel a frame at <paramref name="seconds"/> is drawn with.</summary>
    public static byte RedAt(double seconds) => (byte)Math.Clamp((int)Math.Round(seconds * 100), 0, 255);

    private static Bitmap DrawDefault(HtmlPageRequest request, double seconds)
    {
        int width = (int)Math.Round(request.Width * request.DeviceScaleFactor);
        int height = (int)Math.Round(request.Height * request.DeviceScaleFactor);
        var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        Span<uint> pixels = bitmap.GetPixelSpan<uint>();
        uint opaque = 0xFF000000u | ((uint)RedAt(seconds) << 16) | (40u << 8);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width / 2; x++)
            {
                pixels[(y * width) + x] = opaque;
            }
        }

        return bitmap;
    }

    private sealed class Page(FakeHtmlPageProvider owner, HtmlPageRequest request) : IHtmlPage
    {
        private int _disposed;

        public bool HasFrameContract => owner.HasFrameContract;

        public double? Duration => owner.Duration;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            => Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            // A closed page draws nothing, as the real one.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (owner._lock)
            {
                owner.Renders.Add((seconds, variablesJson));
                owner.RenderedClips.Add((seconds, clipId));
            }

            if (owner.RenderFailure?.Invoke(seconds, variablesJson) is { } failure)
            {
                throw failure;
            }

            return owner.Draw?.Invoke(request, seconds, variablesJson) ?? DrawDefault(request, seconds);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposedPages);
            }
        }
    }
}
