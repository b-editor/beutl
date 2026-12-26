using Beutl.Media.Html;

namespace Beutl.Editor.Html;

/// <summary>What one element of a placed composition shows.</summary>
internal enum HtmlElementRole
{
    /// <summary>The page itself: what is left of the composition when its clips are taken away, such as its background.</summary>
    Page,

    /// <summary>A clip of the composition: drawn by the page, or by Beutl when it is an image, a video or a sound.</summary>
    Clip,

    /// <summary>The sound of a video clip, which is an element of its own.</summary>
    Audio,
}

/// <summary>An element that a composition asks for, with where it goes in a scene whose time and layers it shares.</summary>
/// <param name="ClipId">The <c>id</c> of the clip; empty for the page.</param>
/// <param name="Clip">The clip as the markup gives it; null for the page.</param>
/// <param name="Layer">The layer counted from the layer of the page, which is 0.</param>
/// <param name="Name">The name of the element.</param>
/// <param name="Layout">
/// Where the page puts the image or the video, which the element that Beutl draws it with is given; null when the browser has not said
/// where, and for what the page draws. An image without one is drawn by the page.
/// </param>
/// <param name="LengthIsGuess">
/// Whether the length is the default, because the clip says none and the length of its media could not be found out; for the page,
/// whether it lasts as long as such clips do because the composition says no length. An element that has a length of its own keeps it
/// then.
/// </param>
internal sealed record HtmlPlannedElement(
    string ClipId,
    HtmlElementRole Role,
    HtmlClipInfo? Clip,
    MediaTime Start,
    MediaTime Length,
    int Layer,
    string Name,
    HtmlMediaLayout? Layout = null,
    bool LengthIsGuess = false
);

/// <summary>The elements of a composition, as its file gives them.</summary>
/// <param name="LayoutNotes">
/// What the images and the videos that Beutl draws do not take from the page, or why an image stays in the page; also in
/// <paramref name="Notes"/>.
/// </param>
internal sealed record HtmlCompositionPlan(
    string Path,
    HtmlComposition Composition,
    IReadOnlyList<HtmlPlannedElement> Elements,
    IReadOnlyList<string> Notes,
    IReadOnlyList<HtmlVariableDeclaration> Variables,
    IReadOnlyList<string>? LayoutNotes = null
);

/// <summary>Decides the elements of a composition: when each starts and how long it is, and the layer it is on.</summary>
internal static class HtmlCompositionPlanner
{
    /// <summary>How long a clip that says nothing about its length lasts when the composition does not say either.</summary>
    public const double DefaultClipSeconds = 5;

    // The shortest an element can be: a clip that is zero seconds long still has a place on the timeline.
    private const double MinimumSeconds = 1d / 30;

    /// <summary>The largest composition file that is read; a page of a video is text of a few kilobytes.</summary>
    public const long MaxFileBytes = 32L * 1024 * 1024;

    /// <summary>Reads the file at <paramref name="path"/> and plans its elements.</summary>
    /// <param name="path">The absolute path of the composition's HTML file.</param>
    /// <param name="mediaLength">
    /// Gives the length in seconds of a media file, by its absolute path; null when it cannot tell.
    /// </param>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static HtmlCompositionPlan PlanFile(string path, Func<string, double?>? mediaLength = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (new FileInfo(path).Length > MaxFileBytes)
        {
            throw new IOException(
                $"The HTML file is larger than {MaxFileBytes / (1024 * 1024)} MiB, which a composition is not."
            );
        }

        return Plan(path, File.ReadAllText(path), mediaLength);
    }

    public static HtmlCompositionPlan Plan(string path, string html, Func<string, double?>? mediaLength = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(html);
        string? folder = System.IO.Path.GetDirectoryName(path);
        Func<string, double?>? sourceLength =
            mediaLength is null || folder is null
                ? null
                : src => ResolveLocalPath(folder, src) is { } local ? mediaLength(local) : null;

        HtmlComposition composition = HtmlCompositionReader.Read(html, sourceLength);
        var notes = new List<string>(composition.Notes);
        double compositionLength = composition.Length;

        var timed = new List<(HtmlClipInfo Clip, double Start, double Length, bool Guessed, bool Sound)>(
            composition.Clips.Count
        );
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            double length;
            bool guessed = false;
            if (clip.Duration is { } duration && duration > 0)
            {
                length = duration;
            }
            else if (clip.Kind is HtmlClipKind.Element or HtmlClipKind.Composition && clip.Duration is null)
            {
                length = GetOpenLength(composition, clip.Start);
                notes.Add($"'{clip.Id}' has no data-duration; it lasts until the end of the composition.");
            }
            else if (clip.Duration is null)
            {
                length = DefaultClipSeconds;
                guessed = true;
                notes.Add($"The length of '{clip.Id}' is not known; it lasts {DefaultClipSeconds} seconds.");
            }
            else
            {
                length = MinimumSeconds;
            }

            if (!clip.IsStartResolved)
            {
                notes.Add($"The start of '{clip.Id}' could not be worked out; it starts at 0.");
            }

            if (clip.TrackIndex > HtmlClipLayers.MaxLane)
            {
                notes.Add(
                    $"The data-track-index of '{clip.Id}' is {clip.TrackIndex}; a lane above {HtmlClipLayers.MaxLane} is the lane {HtmlClipLayers.MaxLane}."
                );
            }

            timed.Add((clip, clip.Start, Math.Max(length, MinimumSeconds), guessed, HasSoundElement(clip, folder)));
        }

        var layerInputs = new List<HtmlClipLayerInput>(timed.Count);
        foreach ((HtmlClipInfo clip, double start, double length, _, bool sound) in timed)
        {
            layerInputs.Add(
                new HtmlClipLayerInput(clip.Id, start, start + length, clip.ZIndex, clip.Order, clip.TrackIndex)
            );
            if (sound)
            {
                layerInputs.Add(
                    new HtmlClipLayerInput(
                        AudioKey(clip.Id),
                        start,
                        start + length,
                        clip.ZIndex,
                        clip.Order,
                        clip.TrackIndex,
                        SubOrder: 1
                    )
                );
            }
        }

        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Assign(layerInputs);
        // How long the page lasts: what the root says, or where the clips whose length is known end. A length that is only a guess does not
        // decide it, as it does not decide the length of an element that has one.
        double end = timed.Where(t => !t.Guessed).Select(t => t.Start + t.Length).DefaultIfEmpty(0).Max();
        double pageLength = Math.Max(Math.Max(compositionLength, end), MinimumSeconds);
        bool pageLengthIsGuess = false;
        if (composition.RootDuration is not > 0)
        {
            // A composition that says no length lasts as long as its clips do. Where nothing but a guess says how long one of them is, the
            // page is still made to cover it, so that the page does not end while the clip plays on; the page element is given that when it
            // is made, and a read of the file does not give it to an element that has a length.
            double covering = timed.Select(t => t.Start + t.Length).DefaultIfEmpty(0).Max();
            if (covering > pageLength)
            {
                pageLength = covering;
                pageLengthIsGuess = true;
            }
        }

        var elements = new List<HtmlPlannedElement>(timed.Count + 1)
        {
            new(
                string.Empty,
                HtmlElementRole.Page,
                null,
                MediaTime.Zero,
                MediaTime.FromSeconds(pageLength),
                HtmlClipLayers.BaseLayer,
                System.IO.Path.GetFileNameWithoutExtension(path),
                LengthIsGuess: pageLengthIsGuess
            ),
        };
        foreach ((HtmlClipInfo clip, double start, double length, bool guessed, bool sound) in timed)
        {
            elements.Add(
                new HtmlPlannedElement(
                    clip.Id,
                    HtmlElementRole.Clip,
                    clip,
                    MediaTime.FromSeconds(start),
                    MediaTime.FromSeconds(length),
                    layers[clip.Id],
                    clip.Id,
                    LengthIsGuess: guessed
                )
            );
            if (sound)
            {
                elements.Add(
                    new HtmlPlannedElement(
                        clip.Id,
                        HtmlElementRole.Audio,
                        clip,
                        MediaTime.FromSeconds(start),
                        MediaTime.FromSeconds(length),
                        layers[AudioKey(clip.Id)],
                        clip.Id,
                        LengthIsGuess: guessed
                    )
                );
            }
        }

        return new HtmlCompositionPlan(path, composition, elements, notes, HtmlVariableDeclaration.ReadMarkup(html));
    }

    /// <summary>
    /// How many seconds a clip that says nothing of its length lasts when it starts at <paramref name="start"/>: until the composition ends, where the page's
    /// own clock does, and as long as any other clip where it starts after that.
    /// </summary>
    internal static double GetOpenLength(HtmlComposition composition, double start) =>
        composition.Length > start ? composition.Length - start : DefaultClipSeconds;

    // A video has an element for its sound when Beutl plays its file. A file that is not local is one that only the page could play, and
    // the page has no sound to give: an element for it would be the page drawing the clip a second time.
    private static bool HasSoundElement(HtmlClipInfo clip, string? folder) =>
        clip.Kind == HtmlClipKind.Video
        && clip.HasAudio
        && clip.Source is { } src
        && folder is not null
        && ResolveLocalPath(folder, src) is not null;

    /// <summary>The key that the layering gives the sound of a video.</summary>
    internal static string AudioKey(string clipId) => clipId + "#audio";

    /// <summary>
    /// The file that a <c>src</c> of a composition names, or null for one that is not a local file inside the composition's folder.
    /// </summary>
    /// <remarks>
    /// A composition is a file that anyone can write, and Beutl opens what it names without asking, so a source that leaves the
    /// folder of the composition (a path above it, an absolute path, a network share) or that goes through a link is not read: the
    /// clip stays in the page, which reaches only its own folder as well.
    /// </remarks>
    public static string? ResolveLocalPath(string folder, string src)
    {
        if (string.IsNullOrWhiteSpace(src))
        {
            return null;
        }

        string text = src.Trim();
        // The source of a clip can carry a query or a fragment, which name no file.
        int cut = text.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            // A file URI with a host is a share on another machine, which Windows signs in to when it is opened.
            if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            text = uri.LocalPath;
        }
        else
        {
            text = Uri.UnescapeDataString(text);
        }

        // Two slashes or backslashes at the start name a network share.
        if (text.StartsWith("\\\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        string root = System.IO.Path.GetFullPath(folder);
        string full = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(root, text.Replace('/', System.IO.Path.DirectorySeparatorChar))
        );
        return IsInside(root, full) && !PassesThroughLink(root, full) ? full : null;
    }

    private static bool IsInside(string root, string full)
    {
        string prefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar)
            ? root
            : root + System.IO.Path.DirectorySeparatorChar;
        return full.StartsWith(
            prefix,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );
    }

    // Whether the file, or a folder on the way down to it from the root, is a link. A link is not followed, and where it leads is not
    // looked at: a composition could have it lead to a share on another machine, which opening it would sign in to, and a path
    // that has been resolved through links is only as good as the moment it was looked at. Media behind a link is not read.
    private static bool PassesThroughLink(string root, string full)
    {
        try
        {
            FileSystemInfo current = new FileInfo(full);
            while (current.FullName.Length > root.Length)
            {
                if (current.LinkTarget is not null)
                {
                    return true;
                }

                current = current is FileInfo file ? file.Directory! : ((DirectoryInfo)current).Parent!;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NullReferenceException)
        {
            // A path that cannot be looked at is not one to open.
            return true;
        }

        return false;
    }
}
