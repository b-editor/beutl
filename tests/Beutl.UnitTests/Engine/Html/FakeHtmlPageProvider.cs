using System.Runtime.CompilerServices;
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
    private int _paintOrderQueries;
    private int _active;
    private int _mostActive;

    public List<HtmlPageRequest> Opened { get; } = [];

    public List<(double Seconds, string? Variables)> Renders { get; } = [];

    /// <summary>The time and the clip of each draw of one part of a page; the clip is null for a draw of the whole page.</summary>
    public List<(double Seconds, string? ClipId)> RenderedClips { get; } = [];

    /// <summary>The time and the parts of every draw: null for the whole page, a set for a part or for several clips in one draw.</summary>
    public List<(double Seconds, HtmlClipSet? Parts)> RenderedParts { get; } = [];

    /// <summary>Whether the pages draw several clips in one render, as the browser's do; without it, the engine draws each clip alone.</summary>
    public bool SupportsClipSets { get; set; }

    /// <summary>Whether the pages can draw clips over a picture of what is behind them, as the browser's do.</summary>
    public bool SupportsBackdrop { get; set; }

    /// <summary>The time, the parts and a copy of the picture behind them, of every draw over a backdrop.</summary>
    public List<(double Seconds, HtmlClipSet Parts, Bitmap Backdrop)> RenderedOver { get; } = [];

    /// <summary>What the pages say of the order they paint their clips in, or null for pages that cannot say.</summary>
    public IReadOnlyDictionary<string, int>? PaintOrder { get; set; }

    /// <summary>
    /// What the pages say of the order they paint their clips in at a time, for pages that stack their clips differently as they play;
    /// it is used in place of <see cref="PaintOrder"/> where it is set.
    /// </summary>
    public Func<double, IReadOnlyDictionary<string, int>?>? PaintOrderAt { get; set; }

    /// <summary>
    /// What the pages say of their clips at a time, ranks and styles, in place of <see cref="PaintOrder"/> and <see cref="PaintOrderAt"/>;
    /// the styles are given where the question wants them.
    /// </summary>
    public Func<double, IReadOnlyDictionary<string, HtmlClipPaintInfo>?>? ClipsAt { get; set; }

    /// <summary>The time of each question about the clips and whether it wanted the styles, in the sequence they were asked.</summary>
    public List<(double Seconds, bool Styles)> ClipQueries { get; } = [];

    /// <summary>How many times the pages were asked for their order.</summary>
    public int PaintOrderQueries => Volatile.Read(ref _paintOrderQueries);

    /// <summary>The time of each question about the order, in the sequence they were asked.</summary>
    public List<double> PaintOrderTimes { get; } = [];

    public int DisposedPages => Volatile.Read(ref _disposedPages);

    /// <summary>Whether the pages say that they are as they were when they drew a frame (<see cref="AsItWas"/>), as the browser's do.</summary>
    public bool SupportsReuse { get; set; }

    /// <summary>
    /// Whether the page is as it was when it drew a frame at the first time, now that it is at the second; null says that it is not. The
    /// pages are asked only about a frame that they drew themselves.
    /// </summary>
    public Func<double, double, bool>? AsItWas { get; set; }

    /// <summary>The time of the frame that a page was asked about and the time it was asked to draw, in the sequence they were asked.</summary>
    public List<(double Drawn, double Seconds)> ReuseQuestions { get; } = [];

    /// <summary>What the pages report while they draw a frame at a time, which the frame carries; nothing where it is not set.</summary>
    public Func<double, IReadOnlyList<string>>? WarningsAt { get; set; }

    /// <summary>How long a draw takes, which lets draws on several pages overlap.</summary>
    public TimeSpan RenderDelay { get; set; }

    /// <summary>How long a draw of some parts takes, in place of <see cref="RenderDelay"/> where it is set.</summary>
    public Func<HtmlClipSet?, TimeSpan>? RenderDelayOf { get; set; }

    /// <summary>The most draws that were under way at once, on any pages.</summary>
    public int MostDrawsAtOnce => Volatile.Read(ref _mostActive);

    /// <summary>The page, in the order the pages were opened from 0, of every draw: the time and the parts as in <see cref="RenderedParts"/>.</summary>
    public List<(double Seconds, HtmlClipSet? Parts, int Page)> RenderedOn { get; } = [];

    /// <summary>The frames that the pages drew, in the sequence they were drawn; a frame that was let go of is disposed.</summary>
    public List<HtmlFrame> DrawnFrames { get; } = [];

    /// <summary>How many of the frames that the pages drew are still in memory: held by the cache or by a clip that has not released it.</summary>
    public int FramesInMemory
    {
        get
        {
            lock (_lock)
            {
                return DrawnFrames.Count(f => !f.IsDisposed);
            }
        }
    }

    public double? Duration { get; set; } = 2;

    /// <summary>
    /// What the pages say their length is for the variables that they were last called with, in place of <see cref="Duration"/>, for pages
    /// that take their length from a variable: such a page loads again for new values and says the length that they give.
    /// </summary>
    public Func<string?, double?>? DurationOf { get; set; }

    public bool HasFrameContract { get; set; } = true;

    /// <summary>Returns what opening a page throws, or null to let it open.</summary>
    public Func<HtmlPageRequest, Exception?>? OpenFailure { get; set; }

    /// <summary>Returns what drawing throws, or null to let it draw.</summary>
    public Func<double, string?, Exception?>? RenderFailure { get; set; }

    /// <summary>Draws a frame in place of the default picture.</summary>
    public Func<HtmlPageRequest, double, string?, Bitmap>? Draw { get; set; }

    /// <summary>Draws a frame in place of the default picture, knowing which parts of the page it is asked for.</summary>
    public Func<HtmlPageRequest, double, HtmlClipSet?, Bitmap>? DrawParts { get; set; }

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
        int index;
        lock (_lock)
        {
            index = Opened.Count;
            Opened.Add(request);
        }

        if (OpenFailure?.Invoke(request) is { } failure)
        {
            throw failure;
        }

        return new Page(this, request, index);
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

    private sealed class Page(FakeHtmlPageProvider owner, HtmlPageRequest request, int index) : IHtmlPage
    {
        private readonly ConditionalWeakTable<HtmlFrame, StrongBox<double>> _drawnAt = new();
        private int _disposed;

        // The values that the page has loaded: those it was opened with, and then those of each call that gives some.
        private string? _variables = request.VariablesJson;

        private void Load(string? variablesJson)
        {
            if (variablesJson is not null)
            {
                _variables = variablesJson;
            }
        }

        public bool SupportsReuse => owner.SupportsReuse;

        // The frames that this page drew are known by their time, which is what the page was at when it drew them.
        public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            Drawn(FrameOf(Render(seconds, variablesJson, cancellationToken), seconds), seconds);

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            string? clipId,
            CancellationToken cancellationToken
        ) =>
            Drawn(
                FrameOf(
                    clipId is null
                        ? Render(seconds, variablesJson, cancellationToken)
                        : Render(seconds, variablesJson, clipId, cancellationToken),
                    seconds
                ),
                seconds
            );

        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        ) => Drawn(FrameOf(Render(seconds, variablesJson, clips, cancellationToken), seconds), seconds);

        // The frame of a picture, with what the page reports at the time it was drawn at.
        private HtmlFrame FrameOf(Bitmap bitmap, double seconds) =>
            HtmlFrame.FromBitmap(bitmap, owner.WarningsAt?.Invoke(seconds) ?? []);

        public HtmlFrame? RenderFrameIfChanged(
            double seconds,
            string? variablesJson,
            HtmlClipSet? clips,
            HtmlFrame previous,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Load(variablesJson);
            if (_drawnAt.TryGetValue(previous, out StrongBox<double>? drawn))
            {
                lock (owner._lock)
                {
                    owner.ReuseQuestions.Add((drawn.Value, seconds));
                }

                if (owner.AsItWas?.Invoke(drawn.Value, seconds) ?? false)
                {
                    return null;
                }
            }

            return clips is null
                ? RenderFrame(seconds, variablesJson, cancellationToken)
                : RenderFrame(seconds, variablesJson, clips, cancellationToken);
        }

        private HtmlFrame Drawn(HtmlFrame frame, double seconds)
        {
            _drawnAt.AddOrUpdate(frame, new StrongBox<double>(seconds));
            lock (owner._lock)
            {
                owner.DrawnFrames.Add(frame);
            }

            return frame;
        }

        public bool HasFrameContract => owner.HasFrameContract;

        public double? Duration => owner.DurationOf is { } lengthOf ? lengthOf(_variables) : owner.Duration;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            Render(seconds, variablesJson, clipId: null, cancellationToken);

        public Bitmap Render(double seconds, string? variablesJson, string? clipId, CancellationToken cancellationToken)
        {
            // A closed page draws nothing, as the real one.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            HtmlClipSet? parts = HtmlClipSet.FromClipId(clipId);
            lock (owner._lock)
            {
                owner.Renders.Add((seconds, variablesJson));
                owner.RenderedClips.Add((seconds, clipId));
                owner.RenderedParts.Add((seconds, parts));
                owner.RenderedOn.Add((seconds, parts, index));
            }

            return Draw(seconds, variablesJson, parts);
        }

        public Bitmap Render(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            CancellationToken cancellationToken
        )
        {
            if (clips.TryGetSingle(out string? clipId))
            {
                return Render(seconds, variablesJson, clipId, cancellationToken);
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!owner.SupportsClipSets)
            {
                throw new NotSupportedException("This page draws one part of a composition at a time.");
            }

            lock (owner._lock)
            {
                owner.Renders.Add((seconds, variablesJson));
                owner.RenderedParts.Add((seconds, clips));
                owner.RenderedOn.Add((seconds, clips, index));
            }

            return Draw(seconds, variablesJson, clips);
        }

        public bool SupportsBackdrop => owner.SupportsBackdrop;

        // What a browser does with a backdrop, as far as the clips are boxes: the part over the picture, which is the bottom of the page.
        public HtmlFrame RenderFrame(
            double seconds,
            string? variablesJson,
            HtmlClipSet clips,
            Bitmap backdrop,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!owner.SupportsBackdrop)
            {
                throw new NotSupportedException("This page cannot draw clips over a picture of what is behind them.");
            }

            lock (owner._lock)
            {
                owner.Renders.Add((seconds, variablesJson));
                owner.RenderedParts.Add((seconds, clips));
                owner.RenderedOver.Add((seconds, clips, backdrop.Clone()));
            }

            using Bitmap part = Draw(seconds, variablesJson, clips);
            Bitmap result = backdrop.Clone();
            Span<uint> below = result.GetPixelSpan<uint>();
            ReadOnlySpan<uint> over = part.GetPixelSpan<uint>();
            for (int i = 0; i < below.Length && i < over.Length; i++)
            {
                uint source = over[i];
                uint destination = below[i];
                uint inverse = 255 - (source >> 24);
                uint a = (source >> 24) + (((destination >> 24) * inverse + 127) / 255);
                uint r = ((source >> 16) & 0xFF) + ((((destination >> 16) & 0xFF) * inverse + 127) / 255);
                uint g = ((source >> 8) & 0xFF) + ((((destination >> 8) & 0xFF) * inverse + 127) / 255);
                uint b = (source & 0xFF) + (((destination & 0xFF) * inverse + 127) / 255);
                below[i] =
                    (Math.Min(a, 255u) << 24)
                    | (Math.Min(r, 255u) << 16)
                    | (Math.Min(g, 255u) << 8)
                    | Math.Min(b, 255u);
            }

            return FrameOf(result, seconds);
        }

        public IReadOnlyDictionary<string, int>? GetPaintOrder(
            double seconds,
            string? variablesJson,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Load(variablesJson);
            Interlocked.Increment(ref owner._paintOrderQueries);
            lock (owner._lock)
            {
                owner.PaintOrderTimes.Add(seconds);
            }

            if (!owner.SupportsClipSets)
            {
                return null;
            }

            return owner.PaintOrderAt is { } at ? at(seconds) : owner.PaintOrder;
        }

        public IReadOnlyDictionary<string, HtmlClipPaintInfo>? QueryClips(
            double seconds,
            string? variablesJson,
            bool includeStyles,
            CancellationToken cancellationToken
        )
        {
            Load(variablesJson);
            lock (owner._lock)
            {
                owner.ClipQueries.Add((seconds, includeStyles));
            }

            IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips;
            if (owner.ClipsAt is { } at)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                Interlocked.Increment(ref owner._paintOrderQueries);
                lock (owner._lock)
                {
                    owner.PaintOrderTimes.Add(seconds);
                }

                clips = owner.SupportsClipSets ? at(seconds) : null;
            }
            else
            {
                IReadOnlyDictionary<string, int>? order = GetPaintOrder(seconds, variablesJson, cancellationToken);
                clips = order?.ToDictionary(
                    static pair => pair.Key,
                    static pair => new HtmlClipPaintInfo(pair.Value),
                    StringComparer.Ordinal
                );
            }

            if (clips is null || includeStyles)
            {
                return clips;
            }

            return clips.ToDictionary(
                static pair => pair.Key,
                static pair => new HtmlClipPaintInfo(pair.Value.PaintOrder),
                StringComparer.Ordinal
            );
        }

        private Bitmap Draw(double seconds, string? variablesJson, HtmlClipSet? parts)
        {
            Load(variablesJson);
            int active = Interlocked.Increment(ref owner._active);
            try
            {
                int most;
                while (
                    active > (most = Volatile.Read(ref owner._mostActive))
                    && Interlocked.CompareExchange(ref owner._mostActive, active, most) != most
                ) { }

                TimeSpan delay = owner.RenderDelayOf?.Invoke(parts) ?? owner.RenderDelay;
                if (delay > TimeSpan.Zero)
                {
                    Thread.Sleep(delay);
                }

                if (owner.RenderFailure?.Invoke(seconds, variablesJson) is { } failure)
                {
                    throw failure;
                }

                return owner.DrawParts?.Invoke(request, seconds, parts)
                    ?? owner.Draw?.Invoke(request, seconds, variablesJson)
                    ?? DrawDefault(request, seconds);
            }
            finally
            {
                Interlocked.Decrement(ref owner._active);
            }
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
