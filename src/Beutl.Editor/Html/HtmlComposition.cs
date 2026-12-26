using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Beutl.Media.Html;

namespace Beutl.Editor.Html;

/// <summary>What a clip of a composition is made of, which decides what Beutl draws it with.</summary>
internal enum HtmlClipKind
{
    /// <summary>A DOM element, which the page draws.</summary>
    Element,

    /// <summary>A nested composition: its host is one clip, and what is inside it stays in the page.</summary>
    Composition,

    Image,

    Video,

    Audio,
}

/// <summary>A top-level timed clip of a composition, as its markup gives it.</summary>
/// <param name="Id">The <c>id</c> attribute, which is what the clip is known by.</param>
/// <param name="Order">The place of the clip among the clips, which decides ties of paint order.</param>
/// <param name="StartText">The text of <c>data-start</c>, or null when there is none.</param>
/// <param name="ReferenceId">The clip that a relative <c>data-start</c> follows, or null for an absolute one.</param>
/// <param name="ReferenceOffset">The seconds that a relative <c>data-start</c> adds to the end of that clip.</param>
/// <param name="Start">The start in seconds with the references resolved; zero when they could not be.</param>
/// <param name="IsStartResolved">Whether <see cref="Start"/> follows from the markup.</param>
/// <param name="Duration">The seconds that <c>data-duration</c> gives, or the length that the media has; null when neither does.</param>
/// <param name="IsDurationDeclared">Whether <c>data-duration</c> gives <see cref="Duration"/>.</param>
/// <param name="TrackIndex"><c>data-track-index</c>, the lane the clip is shown in.</param>
/// <param name="ZIndex">The <c>z-index</c> that the markup and the style rules of the page give; null for <c>auto</c>.</param>
/// <param name="Source">
/// The <c>src</c> of a media clip, or the default of the variable that its <c>data-var-src</c> names, or the
/// <c>data-composition-src</c> of a nested composition.
/// </param>
/// <param name="MediaStart">Where in the source a media clip starts, in seconds.</param>
/// <param name="PlaybackRate">The speed of a media clip, 1 for normal.</param>
/// <param name="Volume">The <c>data-volume</c> of a media clip, 1 for normal.</param>
/// <param name="HasAudio">Whether a video says that it has sound.</param>
internal sealed record HtmlClipInfo(
    string Id,
    HtmlClipKind Kind,
    int Order,
    string? StartText,
    string? ReferenceId,
    double ReferenceOffset,
    double Start,
    bool IsStartResolved,
    double? Duration,
    bool IsDurationDeclared,
    int? TrackIndex,
    int? ZIndex,
    string? Source,
    double? MediaStart,
    double? PlaybackRate,
    double? Volume,
    bool HasAudio
)
{
    public double End => Start + (Duration ?? 0);
}

/// <summary>A composition as the text of its HTML file gives it: its size and length, and its top-level timed clips.</summary>
internal sealed record HtmlComposition(
    string? Id,
    int? Width,
    int? Height,
    double? RootDuration,
    IReadOnlyList<HtmlClipInfo> Clips,
    IReadOnlyList<string> Notes
)
{
    /// <summary>The length of the composition: the root's <c>data-duration</c>, or where the last clip ends.</summary>
    public double Length =>
        RootDuration is { } declared && declared > 0 ? declared : Clips.Select(c => c.End).DefaultIfEmpty(0).Max();
}

/// <summary>Reads the clips of a HyperFrames composition from its text, as HyperFrames' own readers do.</summary>
/// <remarks>
/// The root is the outermost element that has <c>data-composition-id</c>, or the <c>body</c> when none has. A clip is an
/// element of the root that has an <c>id</c> and <c>data-start</c> and that no other timed element or composition holds.
/// A nested composition is one clip: what it holds is timed on its own timeline and stays inside it.
/// </remarks>
internal static partial class HtmlCompositionReader
{
    /// <summary>The most clips of one composition that are read: a timeline of more is not one a person edits.</summary>
    public const int MaxClips = 2000;

    // What HyperFrames gives a still picture that does not say how long it stays.
    public const double DefaultImageSeconds = 3;

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceIdPattern();

    /// <summary>Reads the composition of <paramref name="html"/>.</summary>
    /// <param name="html">The text of the HTML file.</param>
    /// <param name="mediaLength">
    /// Gives the length in seconds of the file that a media clip's <c>src</c> names, for a clip that does not say how long it
    /// plays; null when it cannot tell.
    /// </param>
    public static HtmlComposition Read(string html, Func<string, double?>? mediaLength = null) =>
        Read(HtmlDocument.Parse(html), mediaLength);

    public static HtmlComposition Read(HtmlDocument document, Func<string, double?>? mediaLength = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var notes = new List<string>();
        HtmlElement? root = FindRoot(document);
        var styles = new HtmlStyles(document);
        // Read only for a media clip that binds its file to a variable. The first declaration of a variable is the one that a changed
        // value is written to (HtmlCompositionWriter.SetVariableDefaults), so it is the one that is read here.
        var variables = new Lazy<IReadOnlyList<HtmlVariableDeclaration>>(() =>
            HtmlVariableDeclaration.Parse(
                document
                    .Elements.Where(e => !e.IsInert)
                    .Select(e => e.GetValue("data-composition-variables") ?? string.Empty)
            )
        );

        var drafts = new List<Draft>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (HtmlElement element in document.Elements)
        {
            if (!IsClipCandidate(element, root))
            {
                continue;
            }

            string id = element.GetValue("id")!;
            if (!seen.Add(id))
            {
                notes.Add(
                    $"The id '{id}' is on more than one timed element; the first is the clip, the others stay in the page."
                );
                continue;
            }

            if (drafts.Count >= MaxClips)
            {
                notes.Add($"Only the first {MaxClips} clips are read.");
                break;
            }

            drafts.Add(ReadDraft(element, id, drafts.Count, styles, variables, mediaLength));
        }

        IReadOnlyList<HtmlClipInfo> clips = Resolve(drafts, notes);
        return new HtmlComposition(
            root?.GetValue("data-composition-id"),
            ParsePixels(root?.GetValue("data-width")),
            ParsePixels(root?.GetValue("data-height")),
            ParseNumber(root?.GetValue("data-duration")) is { } rootDuration && rootDuration > 0 ? rootDuration : null,
            clips,
            notes
        );
    }

    /// <summary>
    /// Reads <c>data-start</c>: a number of seconds, the id of a clip (its end), or an id followed by <c>+</c> or <c>-</c> and
    /// seconds. Null when it is none of these.
    /// </summary>
    public static bool TryParseStart(string? text, out string? referenceId, out double value)
    {
        referenceId = null;
        value = 0;
        string normalized = (text ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return false;
        }

        if (ParseNumber(normalized) is { } absolute)
        {
            value = absolute;
            return true;
        }

        if (ReferenceIdPattern().IsMatch(normalized))
        {
            referenceId = normalized;
            return true;
        }

        // The seconds are the digits at the end, with one decimal point at most; the operator is in front of them.
        int last = normalized.Length - 1;
        if (!char.IsAsciiDigit(normalized[last]))
        {
            return false;
        }

        int cursor = last;
        while (cursor >= 0 && char.IsAsciiDigit(normalized[cursor]))
        {
            cursor--;
        }

        if (cursor >= 0 && normalized[cursor] == '.')
        {
            cursor--;
            while (cursor >= 0 && char.IsAsciiDigit(normalized[cursor]))
            {
                cursor--;
            }
        }

        int magnitudeStart = cursor + 1;
        int operatorIndex = cursor;
        while (operatorIndex >= 0 && char.IsWhiteSpace(normalized[operatorIndex]))
        {
            operatorIndex--;
        }

        if (operatorIndex < 0 || normalized[operatorIndex] is not ('+' or '-'))
        {
            return false;
        }

        string id = normalized[..operatorIndex].Trim();
        if (!ReferenceIdPattern().IsMatch(id) || ParseNumber(normalized[magnitudeStart..]) is not { } magnitude)
        {
            return false;
        }

        referenceId = id;
        value = normalized[operatorIndex] == '-' ? -magnitude : magnitude;
        return true;
    }

    /// <summary>A finite number in the plain notation of a data attribute; null for anything else.</summary>
    public static double? ParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return
            double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value)
            ? value
            : null;
    }

    private static int? ParsePixels(string? text) =>
        ParseNumber(text) is { } value && value >= 1 && value <= 16384 ? (int)Math.Round(value) : null;

    internal static HtmlElement? FindRoot(HtmlDocument document) =>
        document.FindFirst(e => !e.IsInert && e.Has("data-composition-id"))
        ?? document.FindFirst(e => !e.IsInert && e.Name == "body");

    internal static bool IsClipCandidate(HtmlElement element, HtmlElement? root)
    {
        if (
            element == root
            || element.IsInert
            || !element.Has("data-start")
            || string.IsNullOrEmpty(element.GetValue("id"))
        )
        {
            return false;
        }

        // A clip is in the root, and no other timed element or composition lies between the two.
        for (HtmlElement? ancestor = element.Parent; ; ancestor = ancestor.Parent)
        {
            if (ancestor == root)
            {
                return true;
            }

            if (ancestor is null)
            {
                return root is null;
            }

            if (ancestor.Has("data-start") || ancestor.Has("data-composition-id"))
            {
                return false;
            }
        }
    }

    // The file that a media element or a <source> names: the default of the variable of its data-var-src, which is what the page
    // gives it, when that is a text that is not empty, and else its src.
    private static string? ReadSource(HtmlElement element, Lazy<IReadOnlyList<HtmlVariableDeclaration>> variables) =>
        element.GetValue("data-var-src")?.Trim() is { Length: > 0 } variable
        && variables.Value.FirstOrDefault(v => v.Id == variable)?.Default is { ValueKind: JsonValueKind.String } value
        && value.GetString() is { Length: > 0 } file
            ? file
            : element.GetValue("src");

    private static Draft ReadDraft(
        HtmlElement element,
        string id,
        int order,
        HtmlStyles styles,
        Lazy<IReadOnlyList<HtmlVariableDeclaration>> variables,
        Func<string, double?>? mediaLength
    )
    {
        HtmlClipKind kind = element.Name switch
        {
            "video" => HtmlClipKind.Video,
            "audio" => HtmlClipKind.Audio,
            "img" => HtmlClipKind.Image,
            _ => element.Has("data-composition-id") || element.Has("data-composition-src")
                ? HtmlClipKind.Composition
                : HtmlClipKind.Element,
        };

        string? startText = element.GetValue("data-start");
        string? source = kind is HtmlClipKind.Video or HtmlClipKind.Audio or HtmlClipKind.Image
            ? ReadSource(element, variables)
                ?? (
                    element.Children.FirstOrDefault(c => c.Name == "source") is { } child
                        ? ReadSource(child, variables)
                        : null
                )
            : element.GetValue("data-composition-src");
        bool isMedia = kind is HtmlClipKind.Video or HtmlClipKind.Audio;
        double? mediaStart = isMedia
            ? ParseNumber(element.GetValue("data-media-start")) ?? ParseNumber(element.GetValue("data-playback-start"))
            : null;
        double? rate = isMedia ? ParseNumber(element.GetValue("data-playback-rate")) : null;
        double? volume = isMedia ? ParseNumber(element.GetValue("data-volume")) : null;
        bool hasAudio =
            kind == HtmlClipKind.Video
            && string.Equals(element.GetValue("data-has-audio"), "true", StringComparison.OrdinalIgnoreCase);

        double? declaredDuration = ParseNumber(element.GetValue("data-duration")) is { } d && d >= 0 ? d : null;
        double? duration = declaredDuration;
        if (duration is null)
        {
            if (kind == HtmlClipKind.Image)
            {
                duration = DefaultImageSeconds;
            }
            else if (isMedia && source is { Length: > 0 } && mediaLength?.Invoke(source) is { } length && length > 0)
            {
                // What is left of the file from where the clip starts in it, at the speed it plays.
                double speed = rate is { } r && r > 0 ? r : 1;
                duration = Math.Max(0, length - (mediaStart ?? 0)) / speed;
            }
        }

        int? track =
            ParseNumber(element.GetValue("data-track-index")) is { } t
            && t == Math.Floor(t)
            && Math.Abs(t) < int.MaxValue
                ? (int)t
                : null;
        bool hasStart = TryParseStart(startText, out string? referenceId, out double startValue);
        return new Draft(
            id,
            kind,
            order,
            startText,
            hasStart,
            referenceId,
            startValue,
            duration,
            declaredDuration is not null,
            track,
            styles.GetZIndex(element),
            source,
            mediaStart,
            rate,
            volume,
            hasAudio
        );
    }

    private static IReadOnlyList<HtmlClipInfo> Resolve(List<Draft> drafts, List<string> notes)
    {
        Dictionary<string, double?> starts = ResolveStarts(
            [.. drafts.Select(d => new StartInput(d.Id, d.HasStart, d.ReferenceId, d.Value, d.Duration))],
            notes
        );

        var clips = new List<HtmlClipInfo>(drafts.Count);
        foreach (Draft draft in drafts)
        {
            double? start = starts[draft.Id];
            clips.Add(
                new HtmlClipInfo(
                    draft.Id,
                    draft.Kind,
                    draft.Order,
                    draft.StartText,
                    draft.ReferenceId,
                    draft.ReferenceId is null ? 0 : draft.Value,
                    start ?? 0,
                    start is not null,
                    draft.Duration,
                    draft.DurationDeclared,
                    draft.TrackIndex,
                    draft.ZIndex,
                    draft.Source,
                    draft.MediaStart,
                    draft.PlaybackRate,
                    draft.Volume,
                    draft.HasAudio
                )
            );
        }

        return clips;
    }

    /// <summary>What the start of a clip is worked out from.</summary>
    /// <param name="Value">The seconds of an absolute start, or the offset that a relative one adds to the end of the clip it follows.</param>
    internal readonly record struct StartInput(
        string Id,
        bool HasStart,
        string? ReferenceId,
        double Value,
        double? Duration
    );

    /// <summary>
    /// Works out where each clip starts. A clip that follows another is worked out after it, with a stack of its own and not by
    /// calling back: a file can chain every clip to the one before it, as long as it likes. A clip that cannot be worked out, one
    /// that follows itself included, has null, and a note says why.
    /// </summary>
    internal static Dictionary<string, double?> ResolveStarts(IReadOnlyList<StartInput> inputs, List<string> notes)
    {
        var byId = new Dictionary<string, StartInput>(StringComparer.Ordinal);
        foreach (StartInput input in inputs)
        {
            byId.TryAdd(input.Id, input);
        }

        var starts = new Dictionary<string, double?>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        foreach (StartInput root in inputs)
        {
            if (starts.ContainsKey(root.Id))
            {
                continue;
            }

            stack.Push(root.Id);
            visiting.Add(root.Id);
            while (stack.Count > 0)
            {
                string id = stack.Peek();
                StartInput input = byId[id];
                if (!input.HasStart)
                {
                    notes.Add($"The data-start of '{id}' is not a number or a reference to a clip.");
                    Finish(id, null);
                }
                else if (input.ReferenceId is null)
                {
                    Finish(id, Math.Max(0, input.Value));
                }
                else if (!byId.TryGetValue(input.ReferenceId, out StartInput reference))
                {
                    notes.Add(
                        $"The data-start of '{id}' follows '{input.ReferenceId}', which is not a clip of this composition."
                    );
                    Finish(id, null);
                }
                else if (reference.Duration is not { } referenceDuration)
                {
                    notes.Add($"The data-start of '{id}' follows '{input.ReferenceId}', which has no known length.");
                    Finish(id, null);
                }
                else if (starts.TryGetValue(reference.Id, out double? referenceStart))
                {
                    Finish(
                        id,
                        referenceStart is { } known ? Math.Max(0, known + referenceDuration + input.Value) : null
                    );
                }
                else if (visiting.Contains(reference.Id))
                {
                    notes.Add($"The start of '{id}' follows itself through data-start.");
                    Finish(id, null);
                }
                else
                {
                    // The clip it follows first; this one is looked at again after it.
                    visiting.Add(reference.Id);
                    stack.Push(reference.Id);
                }
            }
        }

        return starts;

        void Finish(string id, double? start)
        {
            starts[id] = start;
            visiting.Remove(id);
            stack.Pop();
        }
    }

    // A clip before the references of its data-start are followed: Value is the seconds of an absolute start, or the offset
    // that a relative one adds to the end of the clip it follows.
    private sealed record Draft(
        string Id,
        HtmlClipKind Kind,
        int Order,
        string? StartText,
        bool HasStart,
        string? ReferenceId,
        double Value,
        double? Duration,
        bool DurationDeclared,
        int? TrackIndex,
        int? ZIndex,
        string? Source,
        double? MediaStart,
        double? PlaybackRate,
        double? Volume,
        bool HasAudio
    );
}
