using Beutl.Media.Html;

namespace Beutl.Editor.Html;

/// <summary>What the editor can tell about a composition's files and about the browser that lays its page out.</summary>
/// <param name="MediaLength">The length in seconds of a media file by its path, or null when it cannot tell.</param>
/// <param name="MediaSize">The size in pixels of the picture of an image or a video by its path, as Beutl draws it, or null.</param>
/// <param name="Pages">Opens the page of the composition in a browser, to ask where it lays out the images and the videos.</param>
/// <param name="FallbackPageSize">The size of the page when the composition does not say: the size of the scene it goes into.</param>
/// <param name="IsAnimated">Whether the picture of an image file by its path has more than one frame, such as an animated GIF.</param>
internal sealed record HtmlCompositionServices(
    Func<string, double?>? MediaLength = null,
    Func<string, HtmlClipKind, (double Width, double Height)?>? MediaSize = null,
    IHtmlPageProvider? Pages = null,
    (int Width, int Height)? FallbackPageSize = null,
    Func<string, bool>? IsAnimated = null
);

/// <summary>
/// Lets an image or a video of a composition look the same as an element of Beutl's own as it does in the page: it asks the browser
/// where the page puts the element, how opaque it is and how it is turned, and gives the element that.
/// </summary>
/// <remarks>
/// <para>
/// The page is asked at several times of the clip, because a page that moves or fades an element while it plays has no one place for
/// it to be. An image is Beutl's own element only where the browser has said where the page puts it: one that the page changes, or
/// that has a style that a position, a size, an opacity and a 2D transform cannot say (a filter, a clip, a blend mode, a border),
/// and one that no browser could be asked about, stays in the page, which draws it as it is. A video is Beutl's own element in any
/// case, because the browser may not have its codec; what Beutl does not draw of it is said in the notes of the plan.
/// </para>
/// </remarks>
internal static class HtmlMediaLayouts
{
    // Where in the clip the browser is asked besides its first and last frames: at the quarters.
    private static readonly double[] s_samples = [0.25, 0.5, 0.75];

    // How far inside the clip its first and last frames are asked, where a fade or a move in or out is: a frame at 60 frames a second,
    // so that a short fade at either end of a long clip is seen.
    private const double EdgeSeconds = 1d / 60;

    /// <param name="plan">The plan of the composition.</param>
    /// <param name="services">What the editor can tell about the files and the browser.</param>
    /// <param name="cancellationToken">Cancels the wait for the browser.</param>
    /// <param name="include">Which of the images and the videos to ask about; null for all of them.</param>
    public static HtmlCompositionPlan Apply(
        HtmlCompositionPlan plan,
        HtmlCompositionServices services,
        CancellationToken cancellationToken = default,
        Func<HtmlPlannedElement, bool>? include = null
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(services);
        if (services.Pages is not { } pages)
        {
            return plan;
        }

        string folder = Path.GetDirectoryName(plan.Path) ?? string.Empty;
        var candidates = new List<HtmlPlannedElement>();
        foreach (HtmlPlannedElement item in plan.Elements)
        {
            if (IsLocalMedia(item, folder) && (include is null || include(item)))
            {
                candidates.Add(item);
            }
        }

        if (candidates.Count == 0)
        {
            return plan;
        }

        int width = plan.Composition.Width ?? services.FallbackPageSize?.Width ?? 0;
        int height = plan.Composition.Height ?? services.FallbackPageSize?.Height ?? 0;
        var notes = new List<string>(plan.Notes);
        var layoutNotes = new List<string>();
        if (width <= 0 || height <= 0)
        {
            layoutNotes.Add(
                "The size of the page is not known, so the images stay drawn by the page and the videos are drawn without the layout the page gives them."
            );
            return plan with { Notes = [.. notes, .. layoutNotes], LayoutNotes = layoutNotes };
        }

        IHtmlPage page;
        try
        {
            page = pages.Open(
                new HtmlPageRequest(folder, Path.GetFileName(plan.Path), width, height),
                cancellationToken
            );
        }
        catch (HtmlPageException ex)
        {
            layoutNotes.Add(
                $"The page could not be opened to see where it puts its images and videos, so the images stay drawn by the page and the videos are drawn without that layout: {ex.Message}"
            );
            return plan with { Notes = [.. notes, .. layoutNotes], LayoutNotes = layoutNotes };
        }

        var replaced = new Dictionary<HtmlPlannedElement, HtmlPlannedElement>(ReferenceEqualityComparer.Instance);
        using (page)
        {
            foreach (HtmlPlannedElement item in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                HtmlPlannedElement decided;
                try
                {
                    decided = Decide(page, item, folder, width, height, services, layoutNotes, cancellationToken);
                }
                catch (HtmlPageException ex)
                {
                    layoutNotes.Add(
                        $"The page could not say where it puts '{item.ClipId}', so from that clip on the images stay drawn by the page and the videos are drawn without that layout: {ex.Message}"
                    );
                    break;
                }

                replaced[item] = decided;
            }
        }

        return plan with
        {
            Elements =
            [
                .. plan.Elements.Select(item =>
                    replaced.TryGetValue(item, out HtmlPlannedElement? changed) ? changed : item
                ),
            ],
            Notes = [.. notes, .. layoutNotes],
            LayoutNotes = layoutNotes,
        };
    }

    /// <summary>What is said of an image or a video whose element is made without having asked a browser; null for anything else.</summary>
    public static string? DescribeUnasked(HtmlCompositionPlan plan, HtmlPlannedElement item)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(item);
        if (!IsLocalMedia(item, Path.GetDirectoryName(plan.Path) ?? string.Empty))
        {
            return null;
        }

        return item.Clip!.Kind == HtmlClipKind.Image
            ? $"The image '{item.ClipId}' stays drawn by the page: the page was not asked where it puts it."
            : $"The video '{item.ClipId}' is drawn by Beutl without what the page does to it: the page was not asked where it puts it.";
    }

    // Whether Beutl can draw the item with an element of its own: an image or a video clip of a file in the composition's folder.
    private static bool IsLocalMedia(HtmlPlannedElement item, string folder) =>
        item
            is {
                Role: HtmlElementRole.Clip,
                Clip: { Kind: HtmlClipKind.Image or HtmlClipKind.Video, Source: { } source }
            }
        && HtmlCompositionPlanner.ResolveLocalPath(folder, source) is not null;

    private static HtmlPlannedElement Decide(
        IHtmlPage page,
        HtmlPlannedElement item,
        string folder,
        int pageWidth,
        int pageHeight,
        HtmlCompositionServices services,
        List<string> notes,
        CancellationToken cancellationToken
    )
    {
        HtmlClipInfo clip = item.Clip!;
        bool isImage = clip.Kind == HtmlClipKind.Image;
        double start = item.Start.ToSeconds();
        double length = Math.Max(item.Length.ToSeconds(), 1d / 30);

        double edge = Math.Min(EdgeSeconds, length / 4);
        double[] times =
        [
            start + edge,
            .. s_samples.Select(fraction => start + (length * fraction)),
            start + length - edge,
        ];
        var samples = new List<HtmlClipMeasure>(times.Length);
        foreach (double time in times)
        {
            IReadOnlyList<HtmlClipMeasure>? measured = page.MeasureClips(time, null, [item.ClipId], cancellationToken);
            if (measured is null)
            {
                // A page that cannot measure says nothing: an image stays drawn by the page, and a video is drawn without the layout.
                return item;
            }

            if (measured.FirstOrDefault(m => m.ClipId == item.ClipId) is { } one)
            {
                samples.Add(one);
            }
        }

        // What the page does that Beutl does not draw, and why the layout is not one place.
        var dropped = new List<string>();
        bool found = samples.Count == times.Length && samples.All(m => m.Found);
        if (!found)
        {
            dropped.Add("the page has no such element");
        }

        List<HtmlClipMeasure> shown = found ? [.. samples.Where(m => m.Visible)] : [];
        if (found && shown.Count < samples.Count)
        {
            dropped.Add(shown.Count == 0 ? "the page does not show it" : "the page does not show it all the time");
        }

        dropped.AddRange(shown.SelectMany(m => m.Unsupported).Distinct(StringComparer.Ordinal));

        string source = HtmlCompositionPlanner.ResolveLocalPath(folder, clip.Source!)!;
        (double Width, double Height)? natural = services.MediaSize?.Invoke(source, clip.Kind);
        if (isImage && natural is not null && services.IsAnimated?.Invoke(source) == true)
        {
            // An image of Beutl's draws the first frame of a picture and does not play the others, which the page does.
            dropped.Add("its picture is animated");
        }

        bool cannotOpen = false;
        if (natural is null && isImage && services.MediaSize is not null)
        {
            // Beutl was asked for the size of the picture and cannot open it (an SVG that its loader refuses is one): an element of
            // Beutl's would draw nothing where the page draws it, whatever size the browser gives it, so the page goes on drawing it.
            dropped.Add("Beutl cannot open its picture");
            cannotOpen = true;
        }
        else if (
            natural is null
            && shown.Count > 0
            && shown[shown.Count / 2] is { NaturalWidth: > 0, NaturalHeight: > 0 } seen
        )
        {
            natural = (seen.NaturalWidth, seen.NaturalHeight);
        }

        HtmlMediaLayout? layout = null;
        if (shown.Count > 0)
        {
            if (natural is { } size)
            {
                var layouts = new List<HtmlMediaLayout>(shown.Count);
                foreach (HtmlClipMeasure sample in shown)
                {
                    HtmlMediaLayout? one = HtmlMediaLayout.Compute(
                        sample,
                        size.Width,
                        size.Height,
                        pageWidth,
                        pageHeight,
                        out string? why
                    );
                    if (one is null)
                    {
                        dropped.Add(why ?? "it cannot be laid out");
                        layouts.Clear();
                        break;
                    }

                    layouts.Add(one);
                }

                if (layouts.Count > 0)
                {
                    // The page puts it somewhere else at another time: it is animated, and an element of Beutl's has one place.
                    if (layouts.Any(l => !l.Matches(layouts[0])))
                    {
                        dropped.Add("the page moves, scales or fades it while it plays");
                    }

                    layout = layouts[layouts.Count / 2];
                }
            }
            else if (!cannotOpen)
            {
                dropped.Add("the size of its picture is not known");
            }
        }

        if (isImage)
        {
            if (dropped.Count > 0)
            {
                notes.Add($"The image '{item.ClipId}' stays drawn by the page: {string.Join(", ", dropped)}.");
                return item;
            }

            return item with
            {
                Layout = layout,
            };
        }

        if (dropped.Count > 0)
        {
            notes.Add(
                $"The video '{item.ClipId}' is drawn by Beutl without what the page does to it: {string.Join(", ", dropped)}."
            );
        }

        return item with
        {
            Layout = layout,
        };
    }
}
