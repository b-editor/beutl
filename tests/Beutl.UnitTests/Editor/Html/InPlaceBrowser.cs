using Beutl.Editor.Html;
using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.UnitTests.Editor.Html;

/// <summary>
/// A browser that puts every image and video where Beutl draws it by itself: at the size of its picture, in the middle of the page. An
/// element that is laid out with what it says has an empty transform.
/// </summary>
internal sealed class InPlaceBrowser : IHtmlPageProvider
{
    private const int Width = 40;
    private const int Height = 20;

    /// <summary>Services that ask this browser; a page that says no size is as large as a scene of 1920 by 1080.</summary>
    public static HtmlCompositionServices Services { get; } =
        new(Pages: new InPlaceBrowser(), FallbackPageSize: (1920, 1080));

    public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request);

    private sealed class Page(HtmlPageRequest request) : IHtmlPage
    {
        public bool HasFrameContract => true;

        public double? Duration => null;

        public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
            double seconds,
            string? variablesJson,
            IReadOnlyList<string> clipIds,
            CancellationToken cancellationToken
        )
        {
            double x = (request.Width - Width) / 2d,
                y = (request.Height - Height) / 2d;
            return
            [
                .. clipIds.Select(id => new HtmlClipMeasure(
                    id,
                    true,
                    "img",
                    true,
                    [x, y, Width, Height],
                    [1, 0, 0, 1, x, y],
                    [0, 0, Width, Height],
                    "fill",
                    "50% 50%",
                    1,
                    Width,
                    Height,
                    []
                )),
            ];
        }

        public void Dispose() { }
    }
}
