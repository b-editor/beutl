using Beutl.Configuration;

namespace Beutl.Editor.Components.PreviewSettingsTab.Models;

// A stretch of the frame's height and what of its width is free in it, as fractions of the frame.
internal readonly record struct SafeBand(double Top, double Bottom, double Left, double Right);

// The part of an upright video that an app leaves free of its own buttons and texts. The numbers are those that the
// service gives for ads, which have more on them than a video without one:
// - TikTok: the template "In-Feed - Standard Version (LTR)" of April 2025, 720 x 1280,
//   https://ads.tiktok.com/help/article/tiktok-auction-in-feed-ads
// - Instagram: 14% at the top, 35% at the bottom and 6% at each side,
//   https://www.facebook.com/business/ads-guide/update/video/instagram-reels
// - YouTube: the overlay for vertical video ads, 1080 x 1920, https://support.google.com/google-ads/answer/13547298
internal sealed record AppSafeArea(PreviewGuideKinds Kind, IReadOnlyList<SafeBand> Bands)
{
    private const double FrameAspect = 9d / 16;
    // Sizes such as 608 x 1080 are 9:16 too.
    private const double AspectTolerance = 0.01;

    public static IReadOnlyList<AppSafeArea> All { get; } =
    [
        new(PreviewGuideKinds.TikTok,
        [
            new SafeBand(160 / 1280d, 560 / 1280d, 80 / 720d, 640 / 720d),
            new SafeBand(560 / 1280d, 840 / 1280d, 80 / 720d, 520 / 720d),
        ]),
        new(PreviewGuideKinds.InstagramReels, [new SafeBand(0.14, 0.65, 0.06, 0.94)]),
        new(PreviewGuideKinds.YouTubeShorts, [new SafeBand(288 / 1920d, 1248 / 1920d, 48 / 1080d, 888 / 1080d)]),
    ];

    public string DisplayName => Kind switch
    {
        PreviewGuideKinds.InstagramReels => Strings.PreviewGuide_InstagramReels,
        PreviewGuideKinds.YouTubeShorts => Strings.PreviewGuide_YouTubeShorts,
        // No language translates it.
        _ => "TikTok",
    };

    // The name on the preview, which has room for three of them.
    public string ShortName => Kind switch
    {
        PreviewGuideKinds.InstagramReels => Strings.PreviewGuide_InstagramReels_Short,
        PreviewGuideKinds.YouTubeShorts => Strings.PreviewGuide_YouTubeShorts_Short,
        _ => DisplayName,
    };

    // The apps show a video of another shape with bars, so the numbers say nothing about its frame.
    public static bool Fits(double width, double height)
        => height > 0 && Math.Abs(width / height / FrameAspect - 1) < AspectTolerance;

    public static IReadOnlyList<AppSafeArea> Selected(PreviewGuideKinds kinds)
        => [.. All.Where(area => kinds.HasFlag(area.Kind))];

    // What is free in all of the areas, from the top down. Neighbors of the same width are one band.
    public static IReadOnlyList<SafeBand> Intersect(IReadOnlyList<AppSafeArea> areas)
    {
        double[] edges = [.. areas.SelectMany(area => area.Bands).SelectMany(band => new[] { band.Top, band.Bottom }).Distinct().Order()];
        var result = new List<SafeBand>();
        for (int i = 0; i + 1 < edges.Length; i++)
        {
            double middle = (edges[i] + edges[i + 1]) / 2;
            double left = 0;
            double right = 1;
            foreach (AppSafeArea area in areas)
            {
                SafeBand band = area.Bands.FirstOrDefault(item => item.Top <= middle && middle <= item.Bottom);
                left = Math.Max(left, band.Left);
                right = Math.Min(right, band.Right);
            }

            if (left >= right) continue;

            if (result.Count > 0 && result[^1] is var last && last.Bottom == edges[i] && last.Left == left && last.Right == right)
                result[^1] = last with { Bottom = edges[i + 1] };
            else
                result.Add(new SafeBand(edges[i], edges[i + 1], left, right));
        }

        return result;
    }
}
